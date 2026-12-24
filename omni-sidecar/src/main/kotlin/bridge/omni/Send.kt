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

    // A fresh identity per run: the receiver approves this key once, by fingerprint, and a test that reuses a
    // key would hide the case where a stranger is refused.
    val identity = JvmEcSigningIdentity.generate("sender-" + System.nanoTime(), PeerRole.DESKTOP)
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
            transferId = "e2e-" + System.currentTimeMillis(),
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
