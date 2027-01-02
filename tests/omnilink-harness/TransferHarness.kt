// A file that arrives and still does not land: the SDK's own OmniFileTransferSender against the core's receiver.
//
//   transfer <fixtures.json> <core-binary> <work-dir>
//
// The property under test is the owner's rule, not the throughput: a phone may put bytes on this machine, and it may
// not make a file appear. The sender runs the whole protocol - open, chunks, commit - and the commit is expected to be
// refused with awaiting_confirmation, with nothing stored and every step in the audit trail.

import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniFileTransferSender
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.TransferManifest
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
import java.security.MessageDigest

val transferJson = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }
fun JsonObject.text(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.part(key: String): JsonObject = get(key)!!.jsonObject

fun transferIdentity(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.text("peerId"),
        role = PeerRole.valueOf(json.text("role")),
        privateKeyPkcs8Hex = json.text("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.text("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun trustFor(peerId: String, fingerprint: String) = PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.*", "desktop.*", "_transfer.*"),
    outboundCapabilities = setOf("chat.*", "desktop.*", "_transfer.*")
)

fun sha256Of(bytes: ByteArray): String =
    MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it.toInt() and 0xff) }

fun main(rawArgs: Array<String>) {
    require(rawArgs.isNotEmpty() && rawArgs[0] == "transfer") {
        "usage: transfer <fixtures.json> <core-binary> <work-dir>"
    }
    val args = rawArgs.drop(1)
    require(args.size >= 3) { "usage: transfer <fixtures.json> <core-binary> <work-dir>" }
    val fixtures = transferJson.parseToJsonElement(File(args[0]).readText()).jsonObject
    val serverIdentity = transferIdentity(fixtures.part("server"))
    val clientIdentity = transferIdentity(fixtures.part("client"))
    val workDir = args[2]
    val store = File(workDir, "incoming")
    val audit = File(workDir, "transfer-audit.jsonl")
    store.deleteRecursively()
    audit.delete()

    val configPath = "$workDir/transfer-config.json"
    File(configPath).writeText(buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        put("transfers", buildJsonObject {
            put("root", store.absolutePath)
            put("audit", audit.absolutePath)
        })
        put("trustedPeers", buildJsonArray {
            add(buildJsonObject {
                put("peerId", clientIdentity.peerId)
                put("publicKeySha256", clientIdentity.publicKeySha256())
                put("trustLevel", "FIRST_PARTY")
                put("inboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*"); add("_transfer.*") })
                put("outboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*"); add("_transfer.*") })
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

    val payload = ByteArray(300_000) { index -> (index % 251).toByte() }
    val source = File(workDir, "payload.bin")
    source.writeBytes(payload)
    val manifest = TransferManifest(
        transferId = "transfer-proof-0001",
        fileName = "payload.bin",
        totalBytes = payload.size.toLong(),
        sha256 = sha256Of(payload),
        chunkBytes = 64 * 1024
    )

    val trust = InMemoryPeerTrustStore(listOf(trustFor(serverIdentity.peerId, serverIdentity.publicKeySha256())))
    val session = OmniTcpClient.connect("127.0.0.1", port, clientIdentity, trust)
    val link = OmniMultiplexedConnection(session)
    val sender = OmniFileTransferSender(link)

    val commit = runBlocking { sender.sendFile(source, manifest) }
    println("[kotlin] commit accepted=${commit.accepted} code=${commit.code} path=${commit.storedPath}")

    verify("the transfer was refused at the commit", !commit.accepted, "the sender reported accepted=true")
    verify("and refused because this machine has not confirmed it", commit.code == "awaiting_confirmation",
        "code was ${commit.code}")

    val stored = store.listFiles()?.filter { file ->
        !file.name.endsWith(".part") && !file.name.endsWith(".manifest") && !file.name.endsWith(".verified")
    } ?: emptyList()
    verify("no file landed in the destination", stored.isEmpty(), "found ${stored.map { it.name }}")
    val partial = store.listFiles()?.firstOrNull { it.name.endsWith(".part") }
    verify("the bytes are held as a partial of the promised size", partial != null && partial.length() == payload.size.toLong(),
        "partial was ${partial?.length()}")

    val auditLines = if (audit.exists()) audit.readLines() else emptyList()
    verify("the audit records the peer and the decision", auditLines.any { it.contains("awaiting_confirmation") && it.contains(clientIdentity.peerId) },
        "audit had ${auditLines.size} lines")
    println("[kotlin] audit: ${auditLines.joinToString(" | ") { it.take(160) }}")

    link.close()
    Thread.sleep(400)
    process.destroy()

    println("----")
    println("TRANSFER CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}
