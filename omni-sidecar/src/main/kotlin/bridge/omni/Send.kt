package bridge.omni

import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.JsonFilePeerTrustStore
import com.omnilink.transport.OmniFileTransferSender
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.PeerAdmissionHandler
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustProfiles
import com.omnilink.transport.TransferManifest
import java.io.File
import java.security.MessageDigest
import kotlinx.coroutines.runBlocking

/**
 * One file, one connection, then out: the sending half of a transfer, used to prove the receiving half with a
 * real peer instead of a fake.
 *
 * It is the same transport the desktop side uses, with the roles swapped: this process is the peer, it pins the
 * receiver's key it was given, and it asks for nothing but the transfer capabilities. It exists so the
 * end-to-end test is two processes talking over a socket with real bytes and real hashes, not a unit test
 * agreeing with itself.
 *
 * Usage: `--send <file> --to <host:port> --pin <receiver fingerprint>`.
 */
fun sendOnce(args: Array<String>): Int {
    val path = option(args, "--send") ?: return usage("--send needs a file")
    val to = option(args, "--to") ?: return usage("--to needs host:port")
    val pin = (option(args, "--pin") ?: "").lowercase()
    if (pin.isEmpty()) return usage("--pin needs the receiver's fingerprint, or the sender would trust anyone")

    val file = File(path)
    if (!file.isFile) return usage("no file at " + path)

    val host = to.substringBeforeLast(':', to)
    val port = to.substringAfterLast(':', "49371").toIntOrNull() ?: 49371

    val dataDir = File(option(args, "--data") ?: defaultDataDir())
    dataDir.mkdirs()

    // The key lives in a file the caller names, because the receiver has to pin this fingerprint *before* the
    // first connection: a key made fresh per run could only ever be refused. --print-fingerprint writes the key
    // and stops, so the test can pin it and then send.
    val identity = loadOrMakeKey(option(args, "--key"))
    if (args.contains("--print-fingerprint")) {
        println("{\"kind\":\"fingerprint\",\"value\":\"" + identity.publicKeySha256() + "\",\"peerId\":\"" + identity.peerId + "\"}")
        System.out.flush()
        return 0
    }

    val trustStore = JsonFilePeerTrustStore(File(dataDir, "sender-peers.json"))
    val admission = PeerAdmissionHandler { candidate ->
        if (candidate.publicKeySha256.lowercase() == pin) {
            PeerTrustProfiles.trustedDesktop(
                candidate = candidate,
                expectedPublicKeySha256 = candidate.publicKeySha256,
                inboundCapabilities = setOf("desktop.notify"),
                outboundCapabilities = Transfers.CAPABILITIES
            )
        } else {
            throw IllegalArgumentException(
                "the receiver at " + host + ":" + port + " is not the pinned key (" +
                    candidate.publicKeySha256.take(16) + "...)"
            )
        }
    }

    val session = OmniTcpClient.connect(host, port, identity, trustStore, admission)
    val connection = OmniMultiplexedConnection(session)
    try {
        val manifest = TransferManifest(
            // A caller may name the transfer id: an approval is keyed by it, so a retry after the owner taps
            // approve has to be the same transfer, not a new one.
            transferId = option(args, "--transfer-id") ?: ("e2e-" + System.currentTimeMillis()),
            fileName = file.name,
            totalBytes = file.length(),
            sha256 = sha256Of(file)
        )
        val reply = runBlocking {
            OmniFileTransferSender(connection).sendFile(file, manifest)
        }
        println(
            "{\"kind\":\"sent\",\"file\":" + quote(file.name) + ",\"bytes\":" + file.length() +
                ",\"sha256\":\"" + manifest.sha256 + "\",\"accepted\":" + reply.accepted +
                ",\"code\":" + quote(reply.code ?: "") + ",\"message\":" + quote(reply.message ?: "") +
                ",\"storedPath\":" + quote(reply.storedPath ?: "") + "}"
        )
        System.out.flush()
        return if (reply.accepted) 0 else 1
    } finally {
        connection.close()
    }
}

/**
 * The sender's key: loaded from the file the caller names, or made and written there.
 *
 * It is a test peer's key in a temporary directory, and it is written as JSON on purpose so a second run of the
 * test uses the same identity - which is the only way a receiver can have pinned it in advance.
 */
internal fun loadOrMakeKey(path: String?): JvmEcSigningIdentity {
    if (path.isNullOrBlank()) return JvmEcSigningIdentity.generate("sender-" + System.nanoTime(), PeerRole.DESKTOP)
    val file = File(path)
    if (file.exists()) {
        val text = file.readText()
        if (text.isNotBlank()) return JvmEcSigningIdentity.import(IdentityStore.parse(text))
    }
    val made = JvmEcSigningIdentity.generate("sender-" + System.nanoTime(), PeerRole.DESKTOP)
    file.parentFile?.mkdirs()
    file.writeText(IdentityStore.toJson(made.export()))
    return made
}

private fun sha256Of(file: File): String {
    val digest = MessageDigest.getInstance("SHA-256")
    file.inputStream().use { stream ->
        val buffer = ByteArray(64 * 1024)
        while (true) {
            val read = stream.read(buffer)
            if (read <= 0) break
            digest.update(buffer, 0, read)
        }
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}

private fun quote(value: String): String {
    val out = StringBuilder("\"")
    for (c in value) {
        when {
            c == '"' -> out.append("\\\"")
            c == '\\' -> out.append("\\\\")
            c == '\n' -> out.append("\\n")
            c == '\r' -> out.append("\\r")
            c < ' ' -> out.append(' ')
            else -> out.append(c)
        }
    }
    return out.append('"').toString()
}

private fun usage(message: String): Int {
    System.err.println("{\"kind\":\"error\",\"message\":" + quote(message) + "}")
    return 2
}
