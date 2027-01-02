// A link that comes back: the SDK's own OmniReliableClient against the core's listener.
//
//   reliable <fixtures.json> <core-binary> <work-dir>
//
// Three things are proved, and they are the three the reliability layer exists for:
//   - the core pings an idle session and the SDK's multiplexer answers without the application seeing it;
//   - when the session dies, the client backs off and reconnects on its own;
//   - a request after the reconnect is answered on the new session.
//
// The core's config carries a heartbeat here and nowhere else: a listener that pinged a client which was not expecting
// it would change the conversation the proof established, so it is asked for explicitly.

import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniReliableClient
import com.omnilink.transport.ReliableConnectionState
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.TransportTrustLevel
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.add
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.io.File

val reliableJson = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }
fun JsonObject.field(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.child(key: String): JsonObject = get(key)!!.jsonObject

fun reliableIdentityFrom(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.field("peerId"),
        role = PeerRole.valueOf(json.field("role")),
        privateKeyPkcs8Hex = json.field("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.field("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun trusted(peerId: String, fingerprint: String) = PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.*", "desktop.*"),
    outboundCapabilities = setOf("chat.*", "desktop.*")
)

fun main(rawArgs: Array<String>) {
    require(rawArgs.isNotEmpty() && rawArgs[0] == "reliable") {
        "usage: reliable <fixtures.json> <core-binary> <work-dir>"
    }
    val args = rawArgs.drop(1)
    require(args.size >= 3) { "usage: reliable <fixtures.json> <core-binary> <work-dir>" }
    val fixtures = reliableJson.parseToJsonElement(File(args[0]).readText()).jsonObject
    val serverIdentity = reliableIdentityFrom(fixtures.child("server"))
    val clientIdentity = reliableIdentityFrom(fixtures.child("client"))
    val workDir = args[2]

    val configPath = "$workDir/reliable-config.json"
    File(configPath).writeText(buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        // One second between pings and one second to wait for the answer: this test runs for seconds, not minutes.
        put("heartbeat", buildJsonObject { put("intervalMs", 1000); put("timeoutMs", 1000) })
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

    val trust = InMemoryPeerTrustStore(listOf(trusted(serverIdentity.peerId, serverIdentity.publicKeySha256())))
    val client = OmniReliableClient(host = "127.0.0.1", port = port, identity = clientIdentity, trustStore = trust)

    fun awaitConnected(excluding: String?, withinMillis: Long): ReliableConnectionState.Connected? {
        val until = System.currentTimeMillis() + withinMillis
        while (System.currentTimeMillis() < until) {
            val state = client.state.value
            if (state is ReliableConnectionState.Connected && state.sessionId != excluding) return state
            Thread.sleep(50)
        }
        return null
    }

    client.start()
    val first = awaitConnected(null, 20_000)
    verify("the client connected on its own", first != null, "never reached Connected: ${client.state.value}")
    println("[kotlin] first session ${first?.sessionId} peer=${first?.peerId}")

    val firstAnswer = runBlocking {
        first?.let {
            client.connectionOrNull()?.request("desktop.system.info", "first".toByteArray(), correlationId = "reliable-1")
        }
    }
    verify("a request is answered on the first session", firstAnswer != null && String(firstAnswer.payload).contains("first"),
        "answer was ${firstAnswer?.payload?.let { String(it) }}")

    // The core pings; the SDK answers in its reader. Wait for one of those lines rather than assuming it happened.
    val pingDeadline = System.currentTimeMillis() + 8_000
    var heartbeatLines = emptyList<String>()
    while (System.currentTimeMillis() < pingDeadline) {
        heartbeatLines = synchronized(lines) { lines.filter { it.startsWith("HEARTBEAT ok") } }
        if (heartbeatLines.isNotEmpty()) break
        Thread.sleep(100)
    }
    verify("the core's heartbeat is answered on an idle session", heartbeatLines.isNotEmpty(),
        "no HEARTBEAT ok line in the core's output")
    println("[kotlin] ${heartbeatLines.firstOrNull() ?: "no heartbeat"}")

    // Kill the session from this side. The supervisor should back off and come back without anybody asking it to.
    val firstSessionId = first?.sessionId ?: ""
    client.connectionOrNull()?.close()
    println("[kotlin] closed the first session on purpose")
    val second = awaitConnected(firstSessionId, 30_000)
    verify("the client reconnected by itself after the session died", second != null,
        "still ${client.state.value} after 30s")
    verify("the reconnected session is a new one", second != null && second.sessionId != firstSessionId,
        "session id did not change")
    println("[kotlin] second session ${second?.sessionId}")

    val secondAnswer = runBlocking {
        second?.let {
            client.connectionOrNull()?.request("desktop.system.info", "second".toByteArray(), correlationId = "reliable-2")
        }
    }
    verify("a request is answered on the session after the reconnect",
        secondAnswer != null && String(secondAnswer.payload).contains("second"),
        "answer was ${secondAnswer?.payload?.let { String(it) }}")

    client.close()
    Thread.sleep(400)
    process.destroy()

    println("----")
    println("RELIABLE CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}
