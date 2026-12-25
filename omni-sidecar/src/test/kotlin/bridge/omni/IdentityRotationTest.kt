package bridge.omni

import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.PeerRole
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Rotation without re-pairing, pinned at the only place it can go wrong: whether a peer accepts a handover.
 *
 * The rule these tests defend: a handover is worth nothing unless it is signed by the key the peer already
 * pinned. A peer that accepted one signed by any other key would be trusting whoever spoke last.
 */
class IdentityRotationTest {

    private fun key(peer: String) = JvmEcSigningIdentity.generate(peer, PeerRole.DESKTOP)

    private fun fingerprintOf(key: JvmEcSigningIdentity): String =
        IdentityRotation.fingerprintOf(key.publicKeyEncoded.toHexString())

    private fun ByteArray.toHexString() = joinToString("") { "%02x".format(it) }

    @Test
    fun `a handover signed by the pinned key is accepted`() {
        val old = key("bridge-old")
        val fresh = key("bridge-new")
        val now = 1_800_000_000_000L
        val handover = IdentityRotation.handover(old, fresh.publicKeyEncoded.toHexString(), now, "n-1")

        val decision = IdentityRotation.accept(handover, fingerprintOf(old), now + 1000)

        assertTrue(decision.reason, decision.accepted)
        assertEquals(fingerprintOf(fresh), decision.newFingerprint)
    }

    @Test
    fun `a handover signed by another key is refused`() {
        val pinned = key("bridge-old")
        val stranger = key("someone-else")
        val fresh = key("bridge-new")
        val now = 1_800_000_000_000L
        // The stranger signs a handover that claims to come from the pinned key.
        val forged = IdentityRotation.statement(
            stranger.publicKeyEncoded.toHexString(), fresh.publicKeyEncoded.toHexString(), now,
            now + 86_400_000L, "n-2"
        )
        val signature = stranger.sign(forged.toByteArray()).joinToString("") { "%02x".format(it) }
        val handover = """{"kind":"identity.rotation","oldPublicKey":"${stranger.publicKeyEncoded.toHexString()}",""" +
            """"newPublicKey":"${fresh.publicKeyEncoded.toHexString()}","issuedAt":$now,""" +
            """"notAfter":${now + 86_400_000L},"nonce":"n-2","signature":"$signature"}"""

        val decision = IdentityRotation.accept(handover, fingerprintOf(pinned), now + 1000)
        assertFalse(decision.accepted)
        assertEquals("not_the_pinned_key", decision.reason)
    }

    @Test
    fun `a tampered handover is refused`() {
        val old = key("bridge-old")
        val fresh = key("bridge-new")
        val other = key("another-new")
        val now = 1_800_000_000_000L
        val handover = IdentityRotation.handover(old, fresh.publicKeyEncoded.toHexString(), now, "n-3")
        // Same signature, different new key: the bytes that were signed no longer match.
        val tampered = handover.replace(fresh.publicKeyEncoded.toHexString(), other.publicKeyEncoded.toHexString())

        val decision = IdentityRotation.accept(tampered, fingerprintOf(old), now + 1000)
        assertFalse(decision.accepted)
        assertEquals("bad_signature", decision.reason)
    }

    @Test
    fun `a handover after its window is refused`() {
        val old = key("bridge-old")
        val fresh = key("bridge-new")
        val now = 1_800_000_000_000L
        val handover = IdentityRotation.handover(old, fresh.publicKeyEncoded.toHexString(), now, "n-4")
        val afterGrace = now + (IdentityRotation.GRACE_DAYS + 1) * 24L * 60 * 60 * 1000

        val decision = IdentityRotation.accept(handover, fingerprintOf(old), afterGrace)
        assertFalse(decision.accepted)
        assertEquals("expired", decision.reason)
    }

    @Test
    fun `a handover from the future waits`() {
        val old = key("bridge-old")
        val fresh = key("bridge-new")
        val now = 1_800_000_000_000L
        val handover = IdentityRotation.handover(old, fresh.publicKeyEncoded.toHexString(), now, "n-5")
        // A clock that is a day behind the signer is not an attack, but a handover dated in the future is not
        // something to accept blind either.
        val decision = IdentityRotation.accept(handover, fingerprintOf(old), now - 24L * 60 * 60 * 1000)
        assertFalse(decision.accepted)
        assertEquals("not_yet_valid", decision.reason)
    }

    @Test
    fun `an empty answer is a refusal, not a crash`() {
        val decision = IdentityRotation.accept("{}", "abc", 1_800_000_000_000L)
        assertFalse(decision.accepted)
        assertEquals("incomplete_handover", decision.reason)
    }

    @Test
    fun `a paired device may not ask for a handover`() {
        assertFalse(Capabilities.forTier("paired").contains(IdentityRotation.CAPABILITY))
        assertTrue(Capabilities.forTier("trusted_partner").contains(IdentityRotation.CAPABILITY))
    }
}
