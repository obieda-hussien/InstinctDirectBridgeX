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

    val identityFile = File(dataDir, "identity.json")
    val identity = if (identityFile.exists()) {
        JvmEcSigningIdentity.import(IdentityStore.read(identityFile))
    } else {
        JvmEcSigningIdentity.generate(peerId(), PeerRole.DESKTOP).also {
            IdentityStore.write(identityFile, it.export())
        }
    }

    val trustStore = JsonFilePeerTrustStore(File(dataDir, "peers.json"))
    val pinFile = File(dataDir, "pinned-fingerprints.txt")

    val admission = PeerAdmissionHandler { candidate ->
        val pins = Pins.read(pinFile)
        if (pins.isEmpty() || candidate.publicKeySha256 in pins) {
            Pins.add(pinFile, candidate.publicKeySha256)
            PeerTrustProfiles.trustedDesktop(
                candidate = candidate,
                expectedPublicKeySha256 = candidate.publicKeySha256,
                inboundCapabilities = Capabilities.INBOUND,
                outboundCapabilities = Capabilities.OUTBOUND
            )
        } else {
            throw IllegalArgumentException(
                "peer " + candidate.peerId + " presented a key that is not pinned on this machine"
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
                val answer = Capabilities.answer(message)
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

    fun answer(message: TransportMessage): String = when (message.capability) {
        "desktop.status" -> """{"ok":true,"peer":"bridge","platform":"windows","protocol":2}"""
        "desktop.tools" -> """{"ok":true,"tools":[]}"""
        else -> """{"ok":false,"error":"unknown_capability","capability":""" + message.capability + """"}"""
    }
}

object Pins {
    fun read(file: File): Set<String> =
        if (!file.exists()) emptySet()
        else file.readLines().map { it.trim().lowercase() }.filter { it.isNotEmpty() }.toSet()

    fun add(file: File, fingerprint: String) {
        if (fingerprint.lowercase() !in read(file)) {
            file.appendText(fingerprint.lowercase() + "\n")
        }
    }
}

object IdentityStore {
    fun write(file: File, exported: com.omnilink.transport.ExportedJvmIdentity) {
        val json = "{\"peerId\":\"" + exported.peerId + "\",\"role\":\"" + exported.role +
            "\",\"privateKeyPkcs8Hex\":\"" + exported.privateKeyPkcs8Hex +
            "\",\"publicKeyX509Hex\":\"" + exported.publicKeyX509Hex + "\"}"
        file.writeText(json)
        file.setReadable(false, false)
        file.setReadable(true, true)
        file.setWritable(false, false)
        file.setWritable(true, true)
    }

    fun read(file: File): com.omnilink.transport.ExportedJvmIdentity {
        val text = file.readText()
        fun field(name: String): String =
            Regex("\"" + name + "\"\\s*:\\s*\"([^\"]*)\"").find(text)?.groupValues?.get(1)
                ?: error("identity file is missing " + name)
        return com.omnilink.transport.ExportedJvmIdentity(
            peerId = field("peerId"),
            role = PeerRole.valueOf(field("role")),
            privateKeyPkcs8Hex = field("privateKeyPkcs8Hex"),
            publicKeyX509Hex = field("publicKeyX509Hex")
        )
    }
}
