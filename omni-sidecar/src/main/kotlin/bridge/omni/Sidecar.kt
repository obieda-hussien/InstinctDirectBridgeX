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
    // The sending half, for the end-to-end test: one file, one connection, then exit. A real peer with a real
    // key over the real transport, because a receiver tested only against itself proves nothing.
    if (args.contains("--ask")) {
        kotlin.system.exitProcess(askOnce(args))
    }

    if (args.contains("--send")) {
        kotlin.system.exitProcess(sendOnce(args))
    }

    val dataDir = File(option(args, "--data") ?: defaultDataDir())
    dataDir.mkdirs()
    val port = option(args, "--port")?.toIntOrNull() ?: OmniTransportConstants.DEFAULT_PORT
    val bind = option(args, "--bind") ?: "0.0.0.0"

    // One reader for the pipe, on purpose. Two `bufferedReader()` calls wrap the same stream twice, and the
    // first one buffers whatever else is already in it: the second read then waits for a line that has
    // already been consumed, the sidecar never prints its hello, and the host reports "started but never
    // reported a usable identity". That was 1.8.0's defect, found on an upgrade.
    val pipe = if (args.contains("--identity-stdin") || args.contains("--catalog-stdin"))
        System.`in`.bufferedReader() else null

    // The long-lived identity comes from the host over stdin, already unprotected with the machine's own
    // secret. This process never writes it to a file: a key in a text file is a key in every backup, every
    // sync client and every support bundle, and an ACL is a promise about who is logged in, not about who
    // can read a file.
    // Off Windows there is no DPAPI, and a private key in a file is what the vault exists to avoid. The
    // portable half of decision 1 is the SDK's own password-encrypted store: the host passes its path and the
    // passphrase arrives in the environment, so neither is ever a command line argument (a command line is
    // readable by every process on the machine).
    val identity = loadPortableIdentity(args) ?: loadIdentity(args, pipe)
    // The handover a peer can ask for is signed by this identity, so it is published here rather than passed
    // through every answer call.
    IdentityRotation.identity = identity

    // Second line on the same pipe: what the host can actually do. The sidecar answers `desktop.tools` from
    // this and nothing else, so the phone sees the machine's real catalogue instead of an empty list, and a
    // tool added on the desktop appears without a second place to update.
    val catalog = loadCatalog(args, pipe)

    // The tier the owner approved, per fingerprint, so a session can be told what it may ask for without
    // reading the pin file again for every message.
    val tiers = java.util.concurrent.ConcurrentHashMap<String, String>()

    val trustStore = JsonFilePeerTrustStore(File(dataDir, "peers.json"))
    val pinFile = File(dataDir, "pinned-fingerprints.txt")
    val pendingFile = File(dataDir, "pending-peers.txt")
    val rejectedFile = File(dataDir, "rejected-fingerprints.txt")

    // Pairing is the owner's decision, not a side effect of a stranger connecting first. A key that is not
    // in the pin file is refused, and recorded where the bridge can show it, so the owner can approve it in
    // the dashboard. There is no window in which an unknown key is trusted - not even the first one, which
    // is exactly what "trust on first use" used to do: whoever connected before the owner did became the
    // machine he trusted.
    // The pins move into the SDK's own trust records at startup, once. An upgrade keeps every pairing, and
    // the old file is renamed rather than deleted so a wrong migration can be undone by hand.
    val migrated = PeerTrust.migrate(pinFile, pendingFile, trustStore)
    if (migrated.moved) {
        System.err.println(
            """{"kind":"migration","pins":"trust-records","written":${migrated.written},""" +
                """"already":${migrated.already},"skipped":${migrated.skipped}}"""
        )
    }

    val admission = PeerAdmissionHandler { candidate ->
        val fingerprint = candidate.publicKeySha256.lowercase()
        // The pin file is the owner's latest answer, because that is still where an approval is written; the
        // trust store is the record for everything that has been migrated out of it. A pin that reappears
        // after a migration is a newer decision than the record, so it wins - and it is never the other way
        // round, or a re-approval at a new tier would be ignored for ever.
        val tier = Pins.tierOf(pinFile, fingerprint)
            ?: PeerTrust.findByFingerprint(trustStore, fingerprint)?.let { PeerTrust.tierOf(it) }
        if (tier != null) {
            tiers[fingerprint] = tier
            // The tier is the owner's answer, and it decides what this peer may ask for. A paired device reads;
            // a trusted partner reads and may ask for the named extras. Neither can ask for anything that is
            // not in the set, and the set is smaller than what the transport would allow.
            PeerTrustProfiles.trustedDesktop(
                candidate = candidate,
                expectedPublicKeySha256 = candidate.publicKeySha256,
                inboundCapabilities = Capabilities.forTier(tier),
                outboundCapabilities = Capabilities.OUTBOUND
            )
        } else {
            if (fingerprint in Pins.read(rejectedFile)) {
                throw IllegalArgumentException("peer " + candidate.peerId + " was refused by the owner on this machine")
            }
            Pending.record(pendingFile, candidate.peerId, fingerprint, candidate.pairingCode)
            throw IllegalArgumentException(
                "peer " + candidate.peerId + " is not paired on this machine: the owner has to approve its key (" +
                    fingerprint.take(16) + "...) in the bridge dashboard first"
            )
        }
    }

    // The host's staging directory: beside the data directory the host gave us, not somewhere of the peer's
    // choosing. The host re-checks the resolved path before it reads a chunk.
    val staging = File(dataDir, "../inbox/.staging").canonicalFile
    staging.mkdirs()

    // Started after the two startup lines have been read through the same reader: the reply pump must not be
    // running while the identity and the catalogue are still on their way.
    val link = pipe?.let { HostLink(it) }

    // The live sessions, by fingerprint, so the owner can end one from the dashboard without removing the pin:
    // removing a pin stops the next connection, and a session that is already open is not the next one.
    val live = java.util.concurrent.ConcurrentHashMap<String, com.omnilink.transport.SecureTransportSession>()
    link?.onControl = { line ->
        if (line.contains("\"op\":\"disconnect\"")) {
            val wanted = Regex("\"peer\":\"([^\"]*)\"").find(line)?.groupValues?.get(1) ?: ""
            val victims = peersToClose(live.keys, wanted).mapNotNull { live[it]?.let { session -> it to session } }
            for ((key, session) in victims) {
                try { session.close() } catch (ignored: Exception) { }
                live.remove(key)
                System.err.println("""{"kind":"disconnected","peer":"""" + key + """"}""")
            }
        }
    }
    link?.start()

    val server = OmniTcpServer(
        identity = identity,
        trustStore = trustStore,
        admissionHandler = admission,
        bindAddress = java.net.InetAddress.getByName(bind),
        port = port
    )

    server.start(onSession = { session ->
        val sessionKey = session.peerTrust.publicKeySha256.lowercase()
        live[sessionKey] = session
        try {
            while (true) {
                val message = session.receive()
                val peerFingerprint = session.peerTrust.publicKeySha256.lowercase()
                val peerTier = tiers[peerFingerprint] ?: "paired"
                val answer = Capabilities.answer(message, catalog, link, session.remotePeerId, peerTier, staging)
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
            live.remove(sessionKey)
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

internal fun option(args: Array<String>, name: String): String? {
    val i = args.indexOf(name)
    return if (i >= 0 && i + 1 < args.size) args[i + 1] else null
}

private fun peerId(): String =
    "bridge-" + (System.getenv("COMPUTERNAME") ?: "windows").lowercase().replace(Regex("[^a-z0-9-]"), "-")

internal fun defaultDataDir(): String =
    System.getenv("LOCALAPPDATA")?.let { it + "\\InstinctDirectBridgeX\\omni" } ?: "./omni-data"

object Capabilities {
    /** What a paired device may ask this machine for. Read-only reports only, on purpose. */
    val INBOUND = setOf("desktop.status", "desktop.tools", "desktop.ping")

    /** What a trusted partner may ask for beyond the read-only trio: what the machine is, and what is in a
     * folder the owner owns. Both read; neither changes anything, and the listing asks first. */
    val INSIGHT = setOf("desktop.info", "desktop.folders")

    /** One screenshot of this machine, and only after the owner approves that specific capture. It is in the
     * partner's set because he allowed it; it is not a standing permission, because the gate asks every time. */
    val SCREEN = setOf("desktop.screenshot")

    /** Moving to a new identity key without re-pairing: the handover is signed by the key the peer already
     * holds, so it is worth nothing to anyone who does not already trust this machine. */
    val ROTATION = setOf(IdentityRotation.CAPABILITY)

    /**
     * The capability set a tier buys. PAIRED is the read-only trio above; TRUSTED_PARTNER adds nothing today -
     * the peer answers the same three - but the set is where a new capability is added, one line at a time,
     * each one a decision the owner made rather than a default that appeared.
     */
    fun forTier(tier: String): Set<String> = when (tier) {
        // A trusted partner reads and may send files. A paired device reads, and never writes: the file
        // capabilities are not in its set at all, so the transport refuses them before any code runs.
        // Files are announced now because a real transfer has run: two processes, a real socket, real bytes,
        // a 1 KB file landing with its hash, an .exe refused by name, and a second file with the same name
        // landing beside the first (tests/transfer_e2e.sh, green on 2026-12-24).
        "trusted_partner" -> INBOUND + Transfers.CAPABILITIES + INSIGHT + SCREEN + ROTATION
        else -> INBOUND
    }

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

    // The defaults are what a caller that knows nothing about transfers gets: no link, no peer, the paired
    // set, and a staging directory that is never used because no transfer can be asked for.
    fun answer(message: TransportMessage, catalog: String, link: HostLink? = null, peerId: String = "",
               tier: String = "paired", staging: java.io.File = java.io.File(".")): String =
        when {
            message.capability in Transfers.CAPABILITIES ->
                Transfers.handle(link, message, peerId, tier, staging)
            message.capability == "desktop.info" -> Insight.info()
            message.capability == "desktop.folders" ->
                Insight.folders(link, message.payload.toString(Charsets.UTF_8), peerId)
            message.capability == "desktop.screenshot" -> Insight.screen(link, peerId)
            message.capability == IdentityRotation.CAPABILITY -> IdentityRotation.answer()
            else -> when (message.capability) {
                "desktop.status" -> """{"ok":true,"peer":"bridge","platform":"windows","protocol":2}"""
                "desktop.tools" -> if (catalog.isBlank()) """{"ok":true,"capabilities":[],"tools":[]}""" else catalog
                "desktop.ping" -> """{"ok":true,"pong":true}"""
                else -> """{"ok":false,"error":"unknown_capability","capability":""" + message.capability + """"}"""
            }
        }
}

object Pins {
    /** A pin line is `fingerprint` or `fingerprint<TAB>tier`; both are read, so an upgrade keeps its pairings. */
    fun read(file: File): Set<String> =
        if (!file.exists()) emptySet()
        else file.readLines().map { it.trim().lowercase().substringBefore('\t') }.filter { it.isNotEmpty() }.toSet()

    /** The tier the owner approved for this fingerprint, or null when it is not pinned at all. */
    fun tierOf(file: File, fingerprint: String): String? {
        if (!file.exists()) return null
        val wanted = fingerprint.lowercase()
        for (line in file.readLines()) {
            val parts = line.trim().split('\t')
            if (parts.isEmpty() || parts[0].lowercase() != wanted) continue
            return if (parts.size > 1 && parts[1].trim().equals("trusted_partner", ignoreCase = true)) "trusted_partner" else "paired"
        }
        return null
    }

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
    val attempts: Int,
    /**
     * The six digits the SDK derives from both long-lived public keys. It is not a secret and it is not
     * consent: it is what the owner compares - "the phone says 482913, the dashboard says 482913" - before
     * approving the key. Showing it is the verification half of pairing; the dashboard approval is the other.
     */
    val pairingCode: String = ""
)

object Pending {
    private const val MaxEntries = 50

    fun read(file: File): List<PendingPeer> =
        if (!file.exists()) emptyList()
        else file.readLines().mapNotNull { line ->
            val parts = line.split('\t')
            if (parts.size < 5 || parts[0].isBlank()) null
            else PendingPeer(parts[0], parts[1], parts[2], parts[3], parts[4].toIntOrNull() ?: 1,
                if (parts.size > 5) parts[5] else "")
        }

    fun record(file: File, peerId: String, fingerprint: String, pairingCode: String = "") {
        val now = java.time.Instant.now().toString()
        val clean = peerId.replace('\t', ' ').replace('\n', ' ').take(120)
        val code = pairingCode.replace('\t', ' ').replace('\n', ' ').take(12)
        val entries = read(file).toMutableList()
        val index = entries.indexOfFirst { it.fingerprint.equals(fingerprint, ignoreCase = true) }
        if (index >= 0) {
            entries[index] = entries[index].copy(lastSeen = now, attempts = entries[index].attempts + 1,
                pairingCode = if (code.isNotEmpty()) code else entries[index].pairingCode)
        } else {
            entries.add(PendingPeer(fingerprint.lowercase(), clean, now, now, 1, code))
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
                listOf(it.fingerprint, it.peerId, it.firstSeen, it.lastSeen, it.attempts.toString(), it.pairingCode)
                    .joinToString("\t")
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
/**
 * The SDK's encrypted store, when the host asked for it.
 *
 * No passphrase means no store: making one up would be a lock with the key taped to it. The host reports
 * "ephemeral" in that case, so the owner can see the key is not being kept rather than guess.
 */
private fun loadPortableIdentity(args: Array<String>): JvmEcSigningIdentity? {
    val path = option(args, "--identity-store") ?: return null
    val passphrase = System.getenv("BRIDGE_OMNI_IDENTITY_PASSPHRASE")
    if (passphrase.isNullOrBlank()) return null

    val store = com.omnilink.transport.EncryptedJvmIdentityStore(File(path))
    val password = passphrase.toCharArray()
    try {
        if (File(path).exists()) {
            return store.load(password)
        }
        val made = JvmEcSigningIdentity.generate(peerId(), PeerRole.DESKTOP)
        store.save(made, password)
        System.err.println("{\"kind\":\"identity-store\",\"store\":\"sdk-encrypted\",\"path\":\"" + path.replace("\\", "/") + "\"}")
        return made
    } finally {
        password.fill('\u0000')
    }
}

private fun loadCatalog(args: Array<String>, pipe: java.io.BufferedReader?): String {
    if (!args.contains("--catalog-stdin") || pipe == null) return ""
    val line = pipe.readLine() ?: return ""
    val trimmed = line.trim()
    if (!trimmed.startsWith("{")) return ""
    return trimmed
}

private fun loadIdentity(args: Array<String>, pipe: java.io.BufferedReader?): JvmEcSigningIdentity {
    if (args.contains("--identity-stdin") && pipe != null) {
        val line = pipe.readLine()
        if (!line.isNullOrBlank()) {
            return JvmEcSigningIdentity.import(IdentityStore.parse(line))
        }
    }
    val generated = JvmEcSigningIdentity.generate(peerId(), PeerRole.DESKTOP)
    println("{\"kind\":\"identity\",\"json\":" + IdentityStore.toJson(generated.export()) + "}")
    System.out.flush()
    return generated
}

/**
 * Which live sessions a disconnect names. Pure, so the matching rule - the exact fingerprint, or the short
 * form the dashboard shows, or everything when nothing is named - is pinned by a test rather than trusted.
 */
internal fun peersToClose(keys: Collection<String>, wanted: String): List<String> {
    val target = wanted.trim().lowercase()
    if (target.isEmpty()) return keys.toList()
    return keys.filter { it.lowercase() == target || it.lowercase().startsWith(target) }
}
