package bridge.omni

import com.omnilink.transport.JsonFilePeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniTcpServer
import com.omnilink.transport.OmniTransportConstants
import com.omnilink.transport.PeerAdmissionHandler
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustProfiles
import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportMessageType
import java.io.File

/**
 * The Windows peer of the OmniLink transport.
 *
 * This process owns the transport and nothing else: the long-lived P-256 identity, the peer trust store,
 * the TCP listener, and the capability answers. It never executes a Windows operation.
 */
fun main(args: Array<String>) {
    val dataDir = File(option(args, "--data") ?: defaultDataDir())
    dataDir.mkdirs()
    val port = option(args, "--port")?.toIntOrNull() ?: OmniTransportConstants.DEFAULT_PORT
    val bind = option(args, "--bind") ?: "0.0.0.0"

    // The long-lived identity comes from the host over stdin, already unprotected with the machine's own
    // secret. This process never writes it to a file: a key in a text file is a key in every backup, every
    // sync client and every support bundle, and an ACL is a promise about who is logged in, not about who
    // can read a file.
    val identity = loadIdentity(args)

    // Second line on the same pipe: what the host can actually do. The sidecar answers `desktop.tools` from
    // this and nothing else, so the phone sees the machine's real catalogue instead of an empty list, and a
    // tool added on the desktop appears without a second place to update.
    val catalog = loadCatalog(args)

    val trustStore = JsonFilePeerTrustStore(File(dataDir, "peers.json"))
    val pinFile = File(dataDir, "pinned-fingerprints.txt")
    val pendingFile = File(dataDir, "pending-peers.txt")
    val rejectedFile = File(dataDir, "rejected-fingerprints.txt")

    // Pairing is the owner's decision, not a side effect of a stranger connecting first. A key that is not
    // in the pin file is refused, and recorded where the bridge can show it, so the owner can approve it in
    // the dashboard. There is no window in which an unknown key is trusted - not even the first one, which
    // is exactly what "trust on first use" used to do: whoever connected before the owner did became the
    // machine he trusted.
    val admission = PeerAdmissionHandler { candidate ->
        val fingerprint = candidate.publicKeySha256.lowercase()
        if (fingerprint in Pins.read(pinFile)) {
            PeerTrustProfiles.trustedDesktop(
                candidate = candidate,
                expectedPublicKeySha256 = candidate.publicKeySha256,
                inboundCapabilities = Capabilities.INBOUND,
                outboundCapabilities = Capabilities.OUTBOUND
            )
        } else {
            if (fingerprint in Pins.read(rejectedFile)) {
                throw IllegalArgumentException("peer " + candidate.peerId + " was refused by the owner on this machine")
            }
            Pending.record(pendingFile, candidate.peerId, fingerprint)
            throw IllegalArgumentException(
                "peer " + candidate.peerId + " is not paired on this machine: the owner has to approve its key (" +
                    fingerprint.take(16) + "...) in the bridge dashboard first"
            )
        }
    }

    val server = OmniTcpServer(
        identity = identity,
        trustStore = trustStore,
        admissionHandler = admission,
        bindAddress = java.net.InetAddress.getByName(bind),
        port = port
    )

    server.start(onSession = { session ->
        try {
            while (true) {
                val message = session.receive()
                val answer = Capabilities.answer(message, catalog)
                session.sendUtf8(
                    capability = Capabilities.ANSWER,
                    text = answer,
                    type = TransportMessageType.RESPONSE,
                    correlationId = message.correlationId
                )
            }
        } catch (closed: Exception) {
            // Peer went away.
        } finally {
            session.close()
        }
    }, onError = { error ->
        System.err.println("""{"kind":"error","message":"${error.message?.replace("\"", "'")}"}""")
    })

    println(
        """{"kind":"hello","peerId":"${identity.peerId}","fingerprint":"${identity.publicKeySha256()}",""" +
            """"port":${server.localPort},"protocolVersion":${OmniTransportConstants.PROTOCOL_VERSION},""" +
            """"capabilities":[${Capabilities.INBOUND.joinToString(",") { "\"" + it + "\"" }}]}"""
    )
    System.out.flush()

    Runtime.getRuntime().addShutdownHook(Thread { server.close() })
    Thread.currentThread().join()
}

private fun option(args: Array<String>, name: String): String? {
    val i = args.indexOf(name)
    return if (i >= 0 && i + 1 < args.size) args[i + 1] else null
}

private fun peerId(): String =
    "bridge-" + (System.getenv("COMPUTERNAME") ?: "windows").lowercase().replace(Regex("[^a-z0-9-]"), "-")

private fun defaultDataDir(): String =
    System.getenv("LOCALAPPDATA")?.let { it + "\\InstinctDirectBridgeX\\omni" } ?: "./omni-data"

object Capabilities {
    /** What a paired device may ask this machine for. Read-only reports only, on purpose. */
    val INBOUND = setOf("desktop.status", "desktop.tools", "desktop.ping")

    /**
     * The only capability name the shipped app accepts on the way back.
     *
     * SecureTransportSession.receive() enforces the capability ACL on every message, responses included
     * (SecureTransportSession.kt:131), and the only names that bypass it are the transport's own
     * ping/pong (PeerTrust.kt:64-65). The app admits a desktop with exactly one inbound capability,
     * desktop.notify (DesktopLinkPolicy.kt:29), so that - not "desktop.status.result" - is the name an
     * answer has to carry, and the question it answers travels in the correlation id.
     */
    const val ANSWER = "desktop.notify"

    /** What this machine may send to the phone: the answers to its own questions, and nothing else. */
    val OUTBOUND = setOf(ANSWER)

    fun answer(message: TransportMessage, catalog: String): String = when (message.capability) {
        "desktop.status" -> """{"ok":true,"peer":"bridge","platform":"windows","protocol":2}"""
        "desktop.tools" -> if (catalog.isBlank()) """{"ok":true,"capabilities":[],"tools":[]}""" else catalog
        "desktop.ping" -> """{"ok":true,"pong":true}"""
        else -> """{"ok":false,"error":"unknown_capability","capability":""" + message.capability + """"}"""
    }
}

object Pins {
    fun read(file: File): Set<String> =
        if (!file.exists()) emptySet()
        else file.readLines().map { it.trim().lowercase() }.filter { it.isNotEmpty() }.toSet()

}

object IdentityStore {
    /** The identity as one JSON object. Written to a pipe, never to a file. */
    fun toJson(exported: com.omnilink.transport.ExportedJvmIdentity): String =
        "{\"peerId\":\"" + exported.peerId + "\",\"role\":\"" + exported.role +
            "\",\"privateKeyPkcs8Hex\":\"" + exported.privateKeyPkcs8Hex +
            "\",\"publicKeyX509Hex\":\"" + exported.publicKeyX509Hex + "\"}"

    fun parse(text: String): com.omnilink.transport.ExportedJvmIdentity {
        fun field(name: String): String =
            Regex("\"" + name + "\"\\s*:\\s*\"([^\"]*)\"").find(text)?.groupValues?.get(1)
                ?: error("identity is missing " + name)
        return com.omnilink.transport.ExportedJvmIdentity(
            peerId = field("peerId"),
            role = PeerRole.valueOf(field("role")),
            privateKeyPkcs8Hex = field("privateKeyPkcs8Hex"),
            publicKeyX509Hex = field("publicKeyX509Hex")
        )
    }
}

/**
 * A key that is not pinned yet, recorded so the owner can see it and decide.
 *
 * The file holds public fingerprints and peer ids only - nothing secret - one entry per line, tab
 * separated, so the bridge can read it without a parser and the owner can read it without a tool.
 */
data class PendingPeer(
    val fingerprint: String,
    val peerId: String,
    val firstSeen: String,
    val lastSeen: String,
    val attempts: Int
)

object Pending {
    private const val MaxEntries = 50

    fun read(file: File): List<PendingPeer> =
        if (!file.exists()) emptyList()
        else file.readLines().mapNotNull { line ->
            val parts = line.split('\t')
            if (parts.size < 5 || parts[0].isBlank()) null
            else PendingPeer(parts[0], parts[1], parts[2], parts[3], parts[4].toIntOrNull() ?: 1)
        }

    fun record(file: File, peerId: String, fingerprint: String) {
        val now = java.time.Instant.now().toString()
        val clean = peerId.replace('\t', ' ').replace('\n', ' ').take(120)
        val entries = read(file).toMutableList()
        val index = entries.indexOfFirst { it.fingerprint.equals(fingerprint, ignoreCase = true) }
        if (index >= 0) {
            entries[index] = entries[index].copy(lastSeen = now, attempts = entries[index].attempts + 1)
        } else {
            entries.add(PendingPeer(fingerprint.lowercase(), clean, now, now, 1))
        }
        // A stranger can knock as often as it likes; the list is for the owner to read, not a log to grow.
        val trimmed = entries.sortedBy { it.lastSeen }.takeLast(MaxEntries)
        write(file, trimmed)
    }

    fun forget(file: File, fingerprint: String) {
        write(file, read(file).filterNot { it.fingerprint.equals(fingerprint, ignoreCase = true) })
    }

    private fun write(file: File, entries: List<PendingPeer>) {
        if (entries.isEmpty()) {
            file.writeText("")
            return
        }
        file.writeText(
            entries.joinToString("\n") {
                listOf(it.fingerprint, it.peerId, it.firstSeen, it.lastSeen, it.attempts.toString()).joinToString("\t")
            } + "\n"
        )
    }
}

/**
 * Reads the identity the host handed over on stdin, or makes one and hands it back on stdout.
 *
 * Both directions are pipes. There is no file here to protect, which is the point: the host is the only
 * thing that persists the key, and it does so with the operating system's own protection.
 */
/**
 * The host's catalogue, as one JSON line on stdin. Anything that is not a JSON object is treated as an empty
 * catalogue rather than an error: a sidecar that refuses to start because a list was malformed takes the
 * whole peer down for a cosmetic reason.
 */
private fun loadCatalog(args: Array<String>): String {
    if (!args.contains("--catalog-stdin")) return ""
    val line = System.`in`.bufferedReader().readLine() ?: return ""
    val trimmed = line.trim()
    if (!trimmed.startsWith("{")) return ""
    return trimmed
}

private fun loadIdentity(args: Array<String>): JvmEcSigningIdentity {
    if (args.contains("--identity-stdin")) {
        val line = System.`in`.bufferedReader().readLine()
        if (!line.isNullOrBlank()) {
            return JvmEcSigningIdentity.import(IdentityStore.parse(line))
        }
    }
    val generated = JvmEcSigningIdentity.generate(peerId(), PeerRole.DESKTOP)
    println("{\"kind\":\"identity\",\"json\":" + IdentityStore.toJson(generated.export()) + "}")
    System.out.flush()
    return generated
}
