package bridge.omni

import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.SessionTrustStore
import java.io.Closeable
import com.omnilink.transport.OmniMultiplexedConnection
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.PeerAdmissionHandler
import com.omnilink.transport.PeerTrustProfiles
import java.io.File

/**
 * One question, one connection, then out: the peer side of a capability that is not a transfer.
 *
 * It exists so `desktop.info` and `desktop.folders` can be proved over a real socket by a real peer rather
 * than by a unit test agreeing with itself - the same reason the sending mode exists for files.
 *
 * Usage: `--ask <capability> --to <host:port> --pin <receiver fingerprint> [--payload <json>]`.
 */
fun askOnce(args: Array<String>): Int {
    val capability = option(args, "--ask") ?: return askUsage("--ask needs a capability name")
    val to = option(args, "--to") ?: return askUsage("--to needs host:port")
    val pin = (option(args, "--pin") ?: "").lowercase()
    if (pin.isEmpty()) return askUsage("--pin needs the receiver's fingerprint")

    val host = to.substringBeforeLast(':', to)
    val port = to.substringAfterLast(':', "49371").toIntOrNull() ?: 49371
    val dataDir = File(option(args, "--data") ?: defaultDataDir())
    dataDir.mkdirs()

    val identity = loadOrMakeKey(option(args, "--key"))
    // The session checks every frame against the record it holds for the peer, so the record has to be in the
    // store the session reads - not only returned from the admission handler.
    val trustStore = AdmittedPeerStore()
    val admission = PeerAdmissionHandler { candidate ->
        if (candidate.publicKeySha256.lowercase() == pin) {
            PeerTrustProfiles.trustedDesktop(
                candidate = candidate,
                expectedPublicKeySha256 = candidate.publicKeySha256,
                // Both directions name the capability: the transport checks the asking side against what the
                // peer may send back, and an answer is not free just because the question was allowed.
                inboundCapabilities = setOf("desktop.notify", capability),
                outboundCapabilities = setOf(capability, "desktop.notify")
            ).also { trustStore.record = it }
        } else {
            throw IllegalArgumentException("the receiver is not the pinned key")
        }
    }

    val session = OmniTcpClient.connect(host, port, identity, trustStore, admission)
    // Requests are correlated on the multiplexed connection, not on the raw session: the session is one reader
    // and one writer, and a question waiting for its answer needs the correlation layer.
    val connection = OmniMultiplexedConnection(session)
    try {
        val payload = option(args, "--payload") ?: ""
        val answer = kotlinx.coroutines.runBlocking {
            connection.requestUtf8(capability = capability, text = payload)
        }
        val text = answer.payload.toString(Charsets.UTF_8)
        println("{\"kind\":\"answer\",\"capability\":" + q(capability) + ",\"answer\":" + q(text) + "}")
        System.out.flush()
        return 0
    } finally {
        connection.close()
    }
}

private fun q(value: String): String {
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

private fun askUsage(message: String): Int {
    System.err.println("{\"kind\":\"error\",\"message\":" + q(message) + "}")
    return 2
}

/** One record, for the one peer this run talks to. The session reads it on every frame. */
private class AdmittedPeerStore : SessionTrustStore {
    @Volatile
    var record: PeerTrustRecord? = null

    override fun get(peerId: String): PeerTrustRecord? = record
    override fun put(record: PeerTrustRecord) { this.record = record }
    override fun remove(peerId: String) { record = null }
    override fun all(): List<PeerTrustRecord> = listOfNotNull(record)
    override fun onPeerChanged(peerId: String, callback: () -> Unit): Closeable = Closeable { }
}
