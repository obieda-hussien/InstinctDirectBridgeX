package bridge.omni

import java.io.BufferedReader
import java.io.File
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * The sidecar's side of a file transfer.
 *
 * The transport belongs to this process; the policy, the owner's approval and the journal belong to the host.
 * So a transfer is not decided here - it is asked about, one frame at a time, over the pipe the host already
 * opened to hand over the identity. This class is that pipe: it writes a request line and waits for the reply
 * with the same id.
 *
 * The reader is the **same** [BufferedReader] the startup lines were read through. A second wrapper over the
 * same stream would buffer the reply and hang the transfer - the defect 1.8.0 shipped as "never reported a
 * usable identity", and not a mistake worth making twice in the same file.
 */
class HostLink(private val pipe: BufferedReader) {

    private val pending = ConcurrentHashMap<String, CountDownLatch>()
    private val replies = ConcurrentHashMap<String, String>()
    private val started = CountDownLatch(1)
    private var counter = 0

    /** Starts reading replies. Called once, after the startup lines have been consumed. */
    fun start() {
        Thread {
            started.countDown()
            try {
                while (true) {
                    val line = pipe.readLine() ?: break
                    val id = fieldOf(line, "id")
                    if (id.isBlank()) continue
                    replies[id] = line
                    pending.remove(id)?.countDown()
                }
            } catch (closed: Exception) {
                // The host went away; every waiting request times out on its own.
            }
        }.apply { isDaemon = true; name = "omni-host-link" }.start()
        started.await(2, TimeUnit.SECONDS)
    }

    /**
     * Sends one frame and waits for its reply. A timeout is an answer too: the caller refuses the transfer
     * rather than hanging the peer's session.
     */
    fun request(kind: String, fields: Map<String, String>, timeoutSeconds: Long = 60): String {
        val id = "x" + (++counter)
        val latch = CountDownLatch(1)
        pending[id] = latch
        val frame = StringBuilder("{\"kind\":\"")
        frame.append(kind).append("\",\"id\":\"").append(id).append('"')
        for ((key, value) in fields) frame.append(",\"").append(key).append("\":").append(quote(value))
        frame.append('}')
        println(frame)
        System.out.flush()

        val answered = latch.await(timeoutSeconds, TimeUnit.SECONDS)
        pending.remove(id)
        if (!answered) return "{\"ok\":false,\"code\":\"host_timeout\",\"message\":\"the bridge did not answer\"}"
        return replies.remove(id) ?: "{\"ok\":false,\"code\":\"host_timeout\",\"message\":\"the bridge did not answer\"}"
    }

    private fun quote(value: String): String {
        if (value.isEmpty()) return "\"\""
        val numeric = value.toLongOrNull()
        if (numeric != null) return numeric.toString()
        val out = StringBuilder("\"")
        for (c in value) {
            when {
                c == '"' -> out.append("\\\"")
                c == '\\' -> out.append("\\\\")
                c == '\n' -> out.append("\\n")
                c == '\r' -> out.append("\\r")
                c == '\t' -> out.append("\\t")
                c < ' ' -> out.append(' ')
                else -> out.append(c)
            }
        }
        return out.append('"').toString()
    }
}

/**
 * Turns one SDK transfer capability into the frames the host understands.
 *
 * The chunk is handed over as a file, not as text in the frame: the transport already gives the bytes a
 * temporary home, and a megabyte of base64 on a line protocol is a way to make both processes slow. The file
 * lives in the host's own staging directory, and the host checks that before it reads it.
 */
object Transfers {

    val CAPABILITIES = setOf("_transfer.open", "_transfer.chunk", "_transfer.commit", "_transfer.cancel")

    /** What a transfer announced at open, kept until its commit, because the commit carries only the id. */
    private data class Manifest(val fileName: String, val totalBytes: String, val sha256: String)

    private val manifests = java.util.concurrent.ConcurrentHashMap<String, Manifest>()

    fun handle(
        link: HostLink?,
        message: com.omnilink.transport.TransportMessage,
        peerId: String,
        tier: String,
        stagingDirectory: File
    ): String {
        if (link == null)
            return "{\"accepted\":false,\"code\":\"transfers_unsupported\",\"message\":\"this bridge cannot receive files\"}"

        val op = message.capability.substringAfter("_transfer.")

        // Each capability carries its payload differently, and the SDK is the authority on which: `open` sends
        // the manifest as JSON, `chunk` sends the raw bytes with the facts in metadata, and `commit` sends the
        // transfer id as a bare string. Reading all three as JSON is what made the first chunk arrive empty.
        val payload = message.payload.toString(Charsets.UTF_8)
        val transferId = when (op) {
            "open" -> text(payload, "transferId")
            "commit" -> payload.trim()
            else -> message.metadata["transferId"] ?: ""
        }
        if (op == "open") {
            // The commit carries only the id, so what was announced at open is kept until then.
            manifests[transferId] = Manifest(text(payload, "fileName"), text(payload, "totalBytes"), text(payload, "sha256"))
        }
        val manifest = manifests[transferId]
        val fields = mutableMapOf(
            "op" to op,
            "peerId" to peerId,
            "tier" to tier,
            "transferId" to transferId,
            "fileName" to (manifest?.fileName ?: ""),
            "totalBytes" to (manifest?.totalBytes ?: "0"),
            "sha256" to (manifest?.sha256 ?: "")
        )

        if (op == "chunk") {
            val offset = message.metadata["offset"] ?: "0"
            val chunkSha = message.metadata["chunkSha256"] ?: ""
            val data = java.util.Base64.getEncoder().encodeToString(message.payload)
            // The staging directory is the host's, known to this process from its own data directory - never
            // a path the peer sent. The host re-checks it anyway before it reads a byte.
            val staging = stagingDirectory
            // The host owns the staging directory; a chunk that arrives with no directory is refused here
            // rather than written somewhere of the peer's choosing.
            if (!staging.isDirectory) return refusal("chunk_path_refused", "no staging directory for this chunk")
            val chunkFile = File(staging, "chunk-" + transferId.take(64) + "-" + offset + ".bin")
            chunkFile.writeBytes(java.util.Base64.getDecoder().decode(data))
            fields["offset"] = offset
            fields["chunkSha256"] = chunkSha
            fields["chunkPath"] = chunkFile.absolutePath
        }

        val reply = link.request("transfer", fields)
        // The host's reply carries its own bookkeeping (kind, id) and the SDK's reply types do not ignore
        // unknown fields, so the answer is rebuilt in exactly the shape the peer's parser expects.
        return when (op) {
            "commit" -> "{\"accepted\":" + bool(reply, "accepted") +
                ",\"storedPath\":" + quoted(reply, "storedPath") +
                ",\"code\":" + quoted(reply, "code") +
                ",\"message\":" + quoted(reply, "message") + "}"
            "open" -> "{\"accepted\":" + bool(reply, "accepted") +
                ",\"nextOffset\":" + number(reply, "nextOffset") +
                ",\"code\":" + quoted(reply, "code") +
                ",\"message\":" + quoted(reply, "message") + "}"
            else -> "{\"accepted\":" + bool(reply, "accepted") +
                ",\"nextOffset\":" + number(reply, "nextOffset") +
                ",\"code\":" + quoted(reply, "code") +
                ",\"message\":" + quoted(reply, "message") + "}"
        }
    }

    private fun bool(json: String, name: String): String =
        if (json.contains("\"" + name + "\":true")) "true" else "false"

    private fun number(json: String, name: String): String {
        val marker = "\"" + name + "\":"
        val at = json.indexOf(marker)
        if (at < 0) return "0"
        var i = at + marker.length
        val start = i
        while (i < json.length && (json[i].isDigit() || json[i] == '-')) i++
        return if (i == start) "0" else json.substring(start, i)
    }

    private fun quoted(json: String, name: String): String {
        val value = fieldOf(json, name)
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

    private fun refusal(code: String, message: String): String =
        "{\"accepted\":false,\"code\":\"$code\",\"message\":\"$message\"}"

    /** A field out of the SDK's JSON payload, without pulling a parser into the sidecar for four strings. */
    private fun text(json: String, name: String): String {
        val marker = "\"" + name + "\""
        val at = json.indexOf(marker)
        if (at < 0) return ""
        val colon = json.indexOf(':', at + marker.length)
        if (colon < 0) return ""
        var i = colon + 1
        while (i < json.length && json[i] == ' ') i++
        if (i >= json.length) return ""
        if (json[i] == '"') {
            val out = StringBuilder()
            i++
            while (i < json.length && json[i] != '"') {
                if (json[i] == '\\' && i + 1 < json.length) {
                    i++
                    when (json[i]) {
                        'n' -> out.append('\n')
                        't' -> out.append('\t')
                        'r' -> out.append('\r')
                        else -> out.append(json[i])
                    }
                } else {
                    out.append(json[i])
                }
                i++
            }
            return out.toString()
        }
        val start = i
        while (i < json.length && (json[i].isDigit() || json[i] == '-' || json[i] == '.')) i++
        return json.substring(start, i)
    }

}

/** A field out of a reply frame the host wrote. File-level so both the reader and the object can use it. */
private fun fieldOf(json: String, name: String): String {
    val marker = "\"" + name + "\":\""
    val at = json.indexOf(marker)
    if (at < 0) return ""
    val start = at + marker.length
    val end = json.indexOf('"', start)
    return if (end < 0) "" else json.substring(start, end)
}
