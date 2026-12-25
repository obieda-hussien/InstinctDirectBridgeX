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

    /** What to do with a control frame from the host. Set before [start]. */
    @Volatile
    var onControl: ((String) -> Unit)? = null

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
                    // A control frame has no id and expects no answer: it is the host telling this process to do
                    // something to a session, not asking a question about a transfer.
                    if (line.contains("\"kind\":\"control\"")) {
                        onControl?.invoke(line)
                        continue
                    }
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
/**
 * The capabilities a trusted partner may ask for beyond reading status: what this machine is, and what is in
 * a folder the owner already owns. Neither can change anything, and the listing is a listing - names, sizes
 * and times, never a file's contents.
 *
 * A folder listing still asks: it goes to the host's confirmation gate first, because "which files does he
 * have" is his information, not the peer's. Without a host to ask, the answer is no.
 */
object Insight {

    /** The only places a listing may look. Home-relative, resolved, and nothing else. */
    private val ALLOWED_ROOTS = listOf("Documents", "Desktop", "Downloads", "Pictures", "inbox")

    private const val MaxEntries = 200

    fun info(): String =
        "{\"ok\":true,\"platform\":" + q(System.getProperty("os.name") ?: "unknown") +
            ",\"arch\":" + q(System.getProperty("os.arch") ?: "unknown") +
            ",\"java\":" + q(System.getProperty("java.version") ?: "unknown") +
            ",\"machine\":" + q(System.getenv("COMPUTERNAME") ?: System.getenv("HOSTNAME") ?: "unknown") +
            ",\"user\":" + q(System.getenv("USERNAME") ?: System.getenv("USER") ?: "unknown") + "}"

    fun folders(link: HostLink?, payload: String, peerId: String): String {
        if (link == null) return "{\"ok\":false,\"error\":\"no_host\"}"

        val asked = text(payload, "path")
        val root = resolve(asked, defaultRoots()) ?: return "{\"ok\":false,\"error\":\"outside_the_allowed_folders\"}"

        // The owner's answer first: a listing of his files is his to allow, once per request.
        // The frame kind is "transfer" with op "approve": one kind on the pipe for every request that goes to
        // the gate, which is the shape the host answers. The first version sent kind "approve" and the host's
        // pump dropped it, so the peer waited out its timeout - the e2e case that caught it is case 5.
        val approval = link.request("transfer", mapOf(
            "op" to "approve",
            "tool" to "omni.folders.list",
            "target" to root.absolutePath,
            "peerId" to peerId
        ))
        if (!approval.contains("\"accepted\":true")) {
            return "{\"ok\":false,\"error\":\"approval_required\",\"detail\":" +
                q(fieldOf(approval, "message")) + "}"
        }

        val entries = root.listFiles()?.sortedBy { it.name.lowercase() }?.take(MaxEntries) ?: emptyList()
        val body = entries.joinToString(",") {
            "{\"name\":" + q(it.name) + ",\"directory\":" + it.isDirectory +
                ",\"bytes\":" + (if (it.isDirectory) 0 else it.length()) +
                ",\"modified\":" + q(java.time.Instant.ofEpochMilli(it.lastModified()).toString()) + "}"
        }
        return "{\"ok\":true,\"path\":" + q(root.absolutePath) + ",\"entries\":[" + body + "]}"
    }

    /**
     * One screenshot, after the owner said yes to this one.
     *
     * The approval is asked first and is per request: there is no standing permission to photograph the
     * screen, because a picture of a screen is whatever happens to be on it - a bank page, a message from
     * someone else. When the owner answers no, the peer is told it needs approval and nothing is captured.
     */
    fun screen(link: HostLink?, peerId: String): String {
        if (link == null) return "{\"ok\":false,\"error\":\"no_host\"}"
        val approval = link.request("transfer", mapOf(
            "op" to "approve",
            "tool" to "omni.screen.capture",
            "target" to "the screen",
            "peerId" to peerId
        ))
        if (!approval.contains("\"accepted\":true")) {
            return "{\"ok\":false,\"error\":\"approval_required\",\"detail\":" +
                q(fieldOf(approval, "message")) + "}"
        }
        // The frame names the tool, not a kind of its own: the host's pump recognises a capture by the tool
        // it asks for, so a line that merely looks like a transfer cannot ask for a picture of the screen.
        val shot = link.request("transfer", mapOf(
            "op" to "capture",
            "tool" to "screen.capture",
            "peerId" to peerId
        ))
        if (!shot.contains("\"ok\":true")) {
            return "{\"ok\":false,\"error\":" + q(fieldOf(shot, "error")) +
                ",\"detail\":" + q(fieldOf(shot, "detail")) + "}"
        }
        return "{\"ok\":true,\"path\":" + q(fieldOf(shot, "path")) +
            ",\"bytes\":" + number(shot, "bytes") +
            ",\"width\":" + number(shot, "width") +
            ",\"height\":" + number(shot, "height") + "}"
    }

    private fun number(json: String, name: String): String {
        val marker = "\"" + name + "\":"
        val at = json.indexOf(marker)
        if (at < 0) return "0"
        var i = at + marker.length
        val start = i
        while (i < json.length && (json[i].isDigit() || json[i] == '-')) i++
        return if (i == start) "0" else json.substring(start, i)
    }

    private fun defaultRoots(): List<File> {
        val home = File(System.getProperty("user.home") ?: ".").canonicalFile
        return ALLOWED_ROOTS.map { File(home, it) }
    }

    /**
     * A folder is allowed only when it is one of the owner's own, or inside one of them. Pure and injectable,
     * so the rule can be pinned by a test with temporary directories instead of the runner's home.
     */
    internal fun resolve(asked: String, roots: List<File>): File? {
        if (asked.isBlank()) return null
        val base = File(System.getProperty("user.home") ?: ".").canonicalFile
        val candidate = try {
            val file = File(asked)
            (if (file.isAbsolute) file else File(base, asked)).canonicalFile
        } catch (e: Exception) {
            return null
        }
        if (!candidate.isDirectory) return null
        val inside = roots.map { it.canonicalFile }.any {
            candidate == it || candidate.path.startsWith(it.path + File.separator)
        }
        // The folder that was asked for, not the root that allowed it: returning the root would quietly list a
        // different directory than the one the peer named, and the test that caught it was the nested case.
        return if (inside) candidate else null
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

    private fun text(json: String, name: String): String {
        val marker = "\"" + name + "\""
        val at = json.indexOf(marker)
        if (at < 0) return ""
        val colon = json.indexOf(':', at + marker.length)
        if (colon < 0) return ""
        var i = colon + 1
        while (i < json.length && json[i] == ' ') i++
        if (i >= json.length || json[i] != '"') return ""
        val out = StringBuilder()
        i++
        while (i < json.length && json[i] != '"') {
            if (json[i] == '\\' && i + 1 < json.length) { i++; out.append(json[i]) } else out.append(json[i])
            i++
        }
        return out.toString()
    }
}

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
