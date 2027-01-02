// What happens when the caps are reached: the SDK 3.1.0 client against a core with room for one session and one
// request in flight.
//
//   limits <fixtures.json> <core-binary> <work-dir>
//
// The property under test is that a cap is something the client can see and handle, not a connection that vanishes:
//   - the second session is turned away in the handshake's own words, with a code it can branch on;
//   - the first session is untouched by that refusal;
//   - a burst on one session either gets answered or gets `_transport.refused` with a retry code, and the session
//     survives it either way.

import com.omnilink.transport.HandshakeRejectedException
import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportTrustLevel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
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

val limitsJson = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }
fun JsonObject.valueOfField(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.branch(key: String): JsonObject = get(key)!!.jsonObject

fun limitsIdentity(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.valueOfField("peerId"),
        role = PeerRole.valueOf(json.valueOfField("role")),
        privateKeyPkcs8Hex = json.valueOfField("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.valueOfField("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun limitsTrust(peerId: String, fingerprint: String) = PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.echo", "desktop.status"),
    outboundCapabilities = setOf("chat.echo", "desktop.status")
)

fun main(rawArgs: Array<String>) {
    require(rawArgs.isNotEmpty() && rawArgs[0] == "limits") {
        "usage: limits <fixtures.json> <core-binary> <work-dir>"
    }
    val args = rawArgs.drop(1)
    require(args.size >= 3) { "usage: limits <fixtures.json> <core-binary> <work-dir>" }
    val fixtures = limitsJson.parseToJsonElement(File(args[0]).readText()).jsonObject
    val serverIdentity = limitsIdentity(fixtures.branch("server"))
    val firstIdentity = limitsIdentity(fixtures.branch("client"))
    val secondIdentity = JvmEcSigningIdentity.generate("omnidev-android-2", PeerRole.ANDROID)
    val workDir = args[2]

    fun entry(identity: JvmEcSigningIdentity) = buildJsonObject {
        put("peerId", identity.peerId)
        put("publicKeySha256", identity.publicKeySha256())
        put("trustLevel", "FIRST_PARTY")
        put("inboundCapabilities", buildJsonArray { add("chat.echo"); add("desktop.status") })
        put("outboundCapabilities", buildJsonArray { add("chat.echo"); add("desktop.status") })
    }

    val configPath = "$workDir/limits-config.json"
    File(configPath).writeText(buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        // One session, one request in flight: the caps are proved by reaching them, not by reading the config.
        put("limits", buildJsonObject { put("maxSessions", 1); put("maxInFlight", 1) })
        // 200 ms per answer, so a burst of six actually fills a queue with room for one instead of racing a responder
        // that answers instantly. This is the core's documented test hook.
        put("respondDelayMs", 200)
        put("trustedPeers", buildJsonArray { add(entry(firstIdentity)); add(entry(secondIdentity)) })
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

    fun store(identity: JvmEcSigningIdentity) =
        InMemoryPeerTrustStore(listOf(limitsTrust(serverIdentity.peerId, serverIdentity.publicKeySha256())))

    val firstSession = OmniTcpClient.connect("127.0.0.1", port, firstIdentity, store(firstIdentity))
    val link = OmniMultiplexedConnection(firstSession)
    val answer = runBlocking { link.request("desktop.status", "first".toByteArray(), correlationId = "first-1") }
    verify("the first session is up and answered", String(answer.payload).contains("first"), "answer was ${String(answer.payload)}")

    // The second session, over the cap. It must be refused in the protocol's words, not dropped.
    var refusalCode: String? = null
    var refusalMessage: String? = null
    try {
        OmniTcpClient.connect("127.0.0.1", port, secondIdentity, store(secondIdentity)).close()
    } catch (rejected: HandshakeRejectedException) {
        refusalCode = rejected.code
        refusalMessage = rejected.message
    } catch (error: Throwable) {
        refusalMessage = error.message
    }
    println("[kotlin] second session refused with code=$refusalCode message=$refusalMessage")
    verify("the session over the cap is refused with a code a client can branch on",
        refusalCode == "server_overloaded", "code was $refusalCode (${refusalMessage ?: "no message"})")

    // The first session must be untouched by that.
    val afterRefusal = runBlocking { link.request("desktop.status", "after".toByteArray(), correlationId = "after-1") }
    verify("the first session still answers after a peer was refused", String(afterRefusal.payload).contains("after"),
        "answer was ${String(afterRefusal.payload)}")

    // A burst on one session with room for one in flight: every request must end in either an answer or a refusal.
    val burst = runBlocking {
        (1..6).map { index ->
            async(Dispatchers.IO) {
                runCatching {
                    link.request("desktop.status", "burst-$index".toByteArray(), correlationId = "burst-$index", timeoutMillis = 15_000)
                }
            }
        }.awaitAll()
    }
    val answered = burst.withIndex().count { (index, outcome) ->
        val message = outcome.getOrNull()
        message != null && message.capability == "desktop.status" && String(message.payload).contains("burst-${index + 1}")
    }
    val refused = burst.count { outcome ->
        val message = outcome.getOrNull()
        message != null && String(message.payload).contains("server_overloaded")
    }
    val broken = burst.count { it.isFailure }
    println("[kotlin] burst: answered=$answered refused=$refused failed=$broken")
    verify("a burst is either answered or refused, never silently dropped", broken == 0,
        "$broken of ${burst.size} requests failed outright: ${burst.firstNotNullOfOrNull { it.exceptionOrNull()?.message }}")
    verify("every request ends in a message the client can read", answered + refused == burst.size,
        "answered=$answered refused=$refused")
    verify("the in-flight cap was actually reached, and said so", refused >= 1,
        "no request was refused: the queue was never full, so the cap was not exercised")

    // And the session survives the burst.
    val afterBurst = runBlocking { link.request("desktop.status", "survivor".toByteArray(), correlationId = "survivor-1") }
    verify("the session survives the burst", String(afterBurst.payload).contains("survivor"),
        "answer was ${String(afterBurst.payload)}")

    val overloadLines = synchronized(lines) { lines.filter { it.startsWith("OVERLOADED") } }
    println("[kotlin] the core said: ${overloadLines.joinToString(" | ") { it.take(90) }}")
    verify("the core logged the refusal it made", overloadLines.isNotEmpty(), "no OVERLOADED line in the core's output")

    link.close()
    Thread.sleep(400)
    process.destroy()

    println("----")
    println("LIMITS CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}
