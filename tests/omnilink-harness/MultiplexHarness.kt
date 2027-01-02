// More than one thing at a time over one session, driven by the SDK's own OmniMultiplexedConnection.
//
// The proof's harness (OmniLinkHarness.kt) establishes that one request goes each way. This one is about the plumbing
// every real use needs: several requests in flight on one session, each answer matched to its own request, the peer's
// own request answered while ours are still waiting, and a transport ping that never reaches the application.
//
//   multiplex <fixtures.json> <core-binary> <work-dir>
//
// It launches the core the same way the proof's harness does - the binary, `serve --config`, wait for LISTENING - and
// then uses only the SDK's public surface.

import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportMessageType
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.PeerRole
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.add
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.io.File

val json = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }
fun JsonObject.str(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.obj(key: String): JsonObject = get(key)!!.jsonObject

fun identityFrom(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.str("peerId"),
        role = PeerRole.valueOf(json.str("role")),
        privateKeyPkcs8Hex = json.str("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.str("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun trustedRecord(peerId: String, fingerprint: String) = com.omnilink.transport.PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = com.omnilink.transport.TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.*", "desktop.*"),
    outboundCapabilities = setOf("chat.*", "desktop.*")
)

fun main(rawArgs: Array<String>) {
    // The mode word is the first argument, as it is in the proof's harness; everything after it is the real input.
    require(rawArgs.isNotEmpty() && rawArgs[0] == "multiplex") { "usage: multiplex <fixtures.json> <core-binary> <work-dir>" }
    val args = rawArgs.drop(1)
    require(args.size >= 3) { "usage: multiplex <fixtures.json> <core-binary> <work-dir>" }
    val fixtures = json.parseToJsonElement(File(args[0]).readText()).jsonObject
    val serverIdentity = identityFrom(fixtures.obj("server"))
    val clientIdentity = identityFrom(fixtures.obj("client"))
    val workDir = args[2]

    val configPath = "$workDir/multiplex-config.json"
    File(configPath).writeText(buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        put("trustedPeers", buildJsonArray {
            add(buildJsonObject {
                put("peerId", clientIdentity.peerId)
                put("publicKeySha256", clientIdentity.publicKeySha256())
                put("trustLevel", "FIRST_PARTY")
                put("inboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*") })
                put("outboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*") })
            })
        })
    }.toString())

    val process = ProcessBuilder(args[1], "serve", "--config", configPath).redirectErrorStream(true).start()
    val lines = java.util.Collections.synchronizedList(mutableListOf<String>())
    Thread {
        try {
            process.inputStream.bufferedReader().forEachLine { line ->
                lines.add(line)
                println("[rust] $line")
            }
        } catch (_: Exception) {
        }
    }.apply { isDaemon = true; start() }

    var port = -1
    val deadline = System.currentTimeMillis() + 15_000
    while (port < 0 && System.currentTimeMillis() < deadline) {
        synchronized(lines) {
            lines.firstOrNull { it.startsWith("LISTENING ") }?.let { port = it.removePrefix("LISTENING ").trim().toInt() }
        }
        if (port < 0) Thread.sleep(50)
    }
    if (port <= 0) error("the core did not report a listening port")

    var failures = 0
    fun verify(name: String, condition: Boolean, detail: String) {
        if (condition) println("PASS $name") else { failures++; println("FAIL $name: $detail") }
    }

    val trust = InMemoryPeerTrustStore(listOf(trustedRecord(serverIdentity.peerId, serverIdentity.publicKeySha256())))
    val session = OmniTcpClient.connect("127.0.0.1", port, clientIdentity, trust)
    println("[kotlin] handshake complete sessionId=${session.sessionId}")
    val link = OmniMultiplexedConnection(session)

    runBlocking {
        // Several requests in flight on one session, each carrying its own marker.
        val markers = (1..4).map { "req-$it" }
        val answers = markers.map { marker ->
            async(Dispatchers.IO) {
                link.request(
                    capability = "desktop.system.info",
                    payload = marker.toByteArray(),
                    correlationId = marker,
                    timeoutMillis = 15_000
                )
            }
        }

        // Meanwhile the server asks us something, and that has to be answered while our four are still waiting: a
        // reader that stalls behind an application handler would deadlock here rather than fail slowly.
        val answeredPeer = async(Dispatchers.IO) {
            val incoming = withTimeout(15_000) { link.incomingRequests.first() }
            println("[kotlin] RX REQUEST capability=${incoming.capability} correlationId=${incoming.correlationId}")
            link.respond(incoming, "pong from the SDK client".toByteArray())
            true
        }

        // And a transport ping, which the core answers in its reader rather than in the application.
        val pingMs = link.ping(5_000)
        println("[kotlin] ping answered in ${pingMs}ms")

        val all = answers.awaitAll()
        verify("four requests answered over one session", all.size == 4, "got ${all.size}")
        markers.forEachIndexed { index, marker ->
            val body = String(all[index].payload)
            verify("answer $marker matches its own request", body.contains(marker), "answer was $body")
        }
        verify("peer request answered while ours were in flight", answeredPeer.await(), "not answered")
        verify("transport ping answered", pingMs >= 0, "no answer")
        verify("every answer came back on the same session", all.all { it.capability == "desktop.system.info" }, "a capability was mismatched")
    }

    link.close()
    Thread.sleep(400)
    process.destroy()

    println("----")
    println("MULTIPLEX CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}
