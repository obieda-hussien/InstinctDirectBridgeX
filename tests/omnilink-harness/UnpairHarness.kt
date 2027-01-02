// A peer that asks to be forgotten: the SDK 3.1.0 client against the core's listener.
//
//   unpair <fixtures.json> <core-binary> <work-dir>
//
// Three things are proved, and the third is the negative control:
//   - the asking peer gets `_transport.unpaired` back before the session closes;
//   - its record is gone, so a second connection is refused;
//   - another paired peer's session is untouched by it.
//
// Running this at all also settles the canonical-hello question: SDK 3.1.0 requires the server's hello to be exactly
// its own encoding of it, and every harness here connects with that client.

import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportMessageType
import com.omnilink.transport.TransportTrustLevel
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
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

val unpairJson = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }
fun JsonObject.say(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.node(key: String): JsonObject = get(key)!!.jsonObject

fun unpairIdentity(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.say("peerId"),
        role = PeerRole.valueOf(json.say("role")),
        privateKeyPkcs8Hex = json.say("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.say("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun pinned(peerId: String, fingerprint: String) = PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.echo", "desktop.status"),
    outboundCapabilities = setOf("chat.echo", "desktop.status")
)

fun main(rawArgs: Array<String>) {
    require(rawArgs.isNotEmpty() && rawArgs[0] == "unpair") {
        "usage: unpair <fixtures.json> <core-binary> <work-dir>"
    }
    val args = rawArgs.drop(1)
    require(args.size >= 3) { "usage: unpair <fixtures.json> <core-binary> <work-dir>" }
    val fixtures = unpairJson.parseToJsonElement(File(args[0]).readText()).jsonObject
    val serverIdentity = unpairIdentity(fixtures.node("server"))
    val askingIdentity = unpairIdentity(fixtures.node("client"))
    // A second paired peer, so "forget me" can be shown to mean me and not everybody.
    val bystanderIdentity = JvmEcSigningIdentity.generate("omnidev-android-b", PeerRole.ANDROID)
    val workDir = args[2]

    fun trustEntry(identity: JvmEcSigningIdentity) = buildJsonObject {
        put("peerId", identity.peerId)
        put("publicKeySha256", identity.publicKeySha256())
        put("trustLevel", "FIRST_PARTY")
        put("inboundCapabilities", buildJsonArray { add("chat.echo"); add("desktop.status") })
        put("outboundCapabilities", buildJsonArray { add("chat.echo"); add("desktop.status") })
    }

    val configPath = "$workDir/unpair-config.json"
    File(configPath).writeText(buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        put("trustedPeers", buildJsonArray { add(trustEntry(askingIdentity)); add(trustEntry(bystanderIdentity)) })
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
        InMemoryPeerTrustStore(listOf(pinned(serverIdentity.peerId, serverIdentity.publicKeySha256())))

    // The bystander connects first and stays connected.
    val bystanderSession = OmniTcpClient.connect("127.0.0.1", port, bystanderIdentity, store(bystanderIdentity))
    val bystanderLink = OmniMultiplexedConnection(bystanderSession)
    // A client answers what the core asks it, which is what every other harness does too. Without this the bystander
    // is a client that only talks and never listens, and the core's own question to it would be left hanging.
    val answering = CoroutineScope(Dispatchers.IO).launch {
        bystanderLink.incomingRequests.collect { request ->
            bystanderLink.respond(request, "bystander-pong".toByteArray())
        }
    }
    val bystanderAnswer = runBlocking {
        bystanderLink.request("desktop.status", "bystander-1".toByteArray(), correlationId = "bystander-1")
    }
    verify("the other paired peer is connected and answered", String(bystanderAnswer.payload).contains("bystander-1"),
        "answer was ${String(bystanderAnswer.payload)}")

    // The asking peer sends unpair and expects the answer before the session goes away.
    val askingSession = OmniTcpClient.connect("127.0.0.1", port, askingIdentity, store(askingIdentity))
    val unpair = TransportMessage(
        type = TransportMessageType.CONTROL,
        capability = "_transport.unpair",
        correlationId = "unpair-1"
    )
    askingSession.send(unpair)
    println("[kotlin] sent _transport.unpair")
    var answer: TransportMessage? = null
    try {
        answer = askingSession.receive()
        println("[kotlin] received ${answer.capability} correlationId=${answer.correlationId}")
    } catch (error: Throwable) {
        println("[kotlin] the session ended before an answer: ${error.message}")
    }
    verify("the core answered _transport.unpaired", answer?.capability == "_transport.unpaired",
        "answer was ${answer?.capability}")
    verify("on the same correlation id", answer?.correlationId == "unpair-1", "correlation was ${answer?.correlationId}")

    // The record is gone: the same identity cannot come back.
    val refused = try {
        OmniTcpClient.connect("127.0.0.1", port, askingIdentity, store(askingIdentity)).close()
        false
    } catch (_: Throwable) {
        true
    }
    verify("the forgotten peer cannot connect again", refused, "the second connection was accepted")

    // And the bystander is untouched.
    val stillThere = try {
        val answerAgain = runBlocking {
            bystanderLink.request("desktop.status", "bystander-2".toByteArray(), correlationId = "bystander-2")
        }
        String(answerAgain.payload).contains("bystander-2")
    } catch (error: Throwable) {
        println("[kotlin] the bystander's session failed: ${error.message}")
        false
    }
    verify("another peer's session survived the unpair", stillThere, "the bystander could not be answered")

    val unpairedLine = synchronized(lines) { lines.firstOrNull { it.startsWith("UNPAIRED ") } }
    println("[kotlin] core said: ${unpairedLine ?: "nothing"}")
    verify("the core reports the record removed", unpairedLine?.contains("recordRemoved=true") == true,
        "line was ${unpairedLine ?: "missing"}")

    answering.cancel()
    bystanderLink.close()
    Thread.sleep(400)
    process.destroy()

    println("----")
    println("UNPAIR CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}
