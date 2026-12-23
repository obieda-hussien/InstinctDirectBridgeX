package bridge.omni

import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.OmniTcpServer
import com.omnilink.transport.PeerAdmissionHandler
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustProfiles
import com.omnilink.transport.TransportMessageType
import java.net.InetAddress
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The protocol path, proven without a phone.
 *
 * The client half reproduces what OmniDev's DesktopLinkTool does: it pins the desktop's fingerprint,
 * admits the peer through PeerTrustProfiles.trustedDesktop with an explicit capability list, sends one
 * capability request and reads the answer. If this passes on the CI runner, the bridge's listener speaks
 * the same contract the installed app speaks.
 */
class PeerLoopTest {

    @Test
    fun `a phone that pins the fingerprint gets an answer to desktop status`() = runBlocking {
        val serverIdentity = JvmEcSigningIdentity.generate("bridge-test", PeerRole.DESKTOP)
        val clientIdentity = JvmEcSigningIdentity.generate("phone-test", PeerRole.ANDROID)
        val fingerprint = serverIdentity.publicKeySha256()

        val server = OmniTcpServer(
            identity = serverIdentity,
            trustStore = InMemoryPeerTrustStore(),
            admissionHandler = PeerAdmissionHandler { candidate ->
                PeerTrustProfiles.trustedDesktop(
                    candidate = candidate,
                    expectedPublicKeySha256 = candidate.publicKeySha256,
                    inboundCapabilities = Capabilities.INBOUND,
                    outboundCapabilities = Capabilities.OUTBOUND
                )
            },
            bindAddress = InetAddress.getLoopbackAddress(),
            port = 0
        )

        server.start(onSession = { session ->
            try {
                val message = session.receive()
                session.sendUtf8(
                    capability = Capabilities.ANSWER,
                    text = Capabilities.answer(message, ""),
                    type = TransportMessageType.RESPONSE,
                    correlationId = message.correlationId
                )
            } finally {
                session.close()
            }
        })

        val session = OmniTcpClient.connect(
            host = "127.0.0.1",
            port = server.localPort,
            identity = clientIdentity,
            trustStore = InMemoryPeerTrustStore(),
            admissionHandler = PeerAdmissionHandler { candidate ->
                PeerTrustProfiles.trustedDesktop(
                    candidate = candidate,
                    expectedPublicKeySha256 = fingerprint,
                    inboundCapabilities = setOf("desktop.notify"),
                    outboundCapabilities = setOf("desktop.status")
                )
            }
        )

        try {
            session.sendUtf8("desktop.status", "{}")
            val reply = withTimeout(15_000) { session.receive() }
            // The phone's own inbound list is the contract: an answer that arrives under any other
            // name is refused by SecureTransportSession.receive() before the app ever sees it.
            assertEquals(Capabilities.ANSWER, reply.capability)
            assertTrue(String(reply.payload), String(reply.payload).contains("\"windows\""))
        } finally {
            session.close()
            server.close()
        }
    }

    @Test
    fun `a phone that pins the wrong fingerprint is rejected`() = runBlocking {
        val serverIdentity = JvmEcSigningIdentity.generate("bridge-test", PeerRole.DESKTOP)
        val clientIdentity = JvmEcSigningIdentity.generate("phone-test", PeerRole.ANDROID)

        val server = OmniTcpServer(
            identity = serverIdentity,
            trustStore = InMemoryPeerTrustStore(),
            admissionHandler = PeerAdmissionHandler { candidate ->
                PeerTrustProfiles.trustedDesktop(
                    candidate = candidate,
                    expectedPublicKeySha256 = candidate.publicKeySha256,
                    inboundCapabilities = Capabilities.INBOUND,
                    outboundCapabilities = Capabilities.OUTBOUND
                )
            },
            bindAddress = InetAddress.getLoopbackAddress(),
            port = 0
        )
        server.start(onSession = { it.close() })

        var rejected = false
        try {
            OmniTcpClient.connect(
                host = "127.0.0.1",
                port = server.localPort,
                identity = clientIdentity,
                trustStore = InMemoryPeerTrustStore(),
                admissionHandler = PeerAdmissionHandler { candidate ->
                    PeerTrustProfiles.trustedDesktop(
                        candidate = candidate,
                        expectedPublicKeySha256 = "00".repeat(32),
                        inboundCapabilities = setOf("desktop.notify"),
                        outboundCapabilities = setOf("desktop.status")
                    )
                }
            ).close()
        } catch (_: Exception) {
            rejected = true
        } finally {
            server.close()
        }
        assertTrue("a mismatched fingerprint must not produce a usable session", rejected)
    }
}
