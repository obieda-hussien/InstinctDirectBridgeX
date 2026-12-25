package bridge.omni

import com.omnilink.transport.SigningIdentity
import java.security.KeyFactory
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.X509EncodedKeySpec

/**
 * Moving this machine to a new identity key without asking every paired device to pair again.
 *
 * The problem: a peer trusts a fingerprint, and a new key has a new fingerprint. The tempting answer - "just
 * trust the new key when it shows up" - throws away the only thing the pin was for.
 *
 * So a rotation is a handover signed by the key the peer already holds. The peer checks the signer against its
 * own pin, not against anything the sender claims, and only then learns the new fingerprint. A peer that never
 * asks keeps working on the old key for the whole grace window, and a peer that does not know the capability
 * simply never asks: the handover is pulled, never pushed.
 */
object IdentityRotation {

    /** The capability a peer asks for. Trusted partners only, like everything else that is not a status read. */
    const val CAPABILITY = "identity.rotation"

    /** The feature name both sides advertise when they understand a handover. */
    const val FEATURE = "identity_rotation_v1"

    /** How long the old key stays valid for peers that have not asked yet. */
    const val GRACE_DAYS = 30

    /** Clock skew allowed on the issued-at time, so two machines a minute apart do not refuse each other. */
    const val SKEW_MS = 5 * 60 * 1000L

    /** Set once at startup: the identity that signs a handover. */
    @Volatile
    var identity: SigningIdentity? = null

    fun fingerprintOf(publicKeyHex: String): String {
        val digest = MessageDigest.getInstance("SHA-256")
        return digest.digest(publicKeyHex.hexToBytes()).joinToString("") { "%02x".format(it) }
    }

    /**
     * What is signed. Written by hand and field by field, not by a serializer: the bytes a peer verifies have
     * to be the same bytes on both sides for years, and a serializer's field order is not a promise.
     */
    fun statement(
        oldPublicKeyHex: String,
        newPublicKeyHex: String,
        issuedAtMs: Long,
        notAfterMs: Long,
        nonce: String
    ): String =
        "instinct-identity-rotation-v1\n" +
            "old=" + oldPublicKeyHex.lowercase() + "\n" +
            "new=" + newPublicKeyHex.lowercase() + "\n" +
            "issuedAt=" + issuedAtMs + "\n" +
            "notAfter=" + notAfterMs + "\n" +
            "nonce=" + nonce + "\n"

    /** The handover, signed by the identity that is being replaced. */
    fun handover(
        old: SigningIdentity,
        newPublicKeyHex: String,
        nowMs: Long,
        nonce: String
    ): String {
        val oldHex = old.publicKeyEncoded.toHex()
        val issuedAt = nowMs
        val notAfter = nowMs + GRACE_DAYS * 24L * 60 * 60 * 1000
        val text = statement(oldHex, newPublicKeyHex, issuedAt, notAfter, nonce)
        val signature = old.sign(text.toByteArray(Charsets.UTF_8)).toHex()
        return "{" +
            "\"kind\":\"identity.rotation\"," +
            "\"oldPublicKey\":" + quote(oldHex) + "," +
            "\"newPublicKey\":" + quote(newPublicKeyHex.lowercase()) + "," +
            "\"issuedAt\":" + issuedAt + "," +
            "\"notAfter\":" + notAfter + "," +
            "\"nonce\":" + quote(nonce) + "," +
            "\"signature\":" + quote(signature) + "," +
            "\"feature\":" + quote(FEATURE) +
            "}"
    }

    /** Why a handover was refused. `accepted` carries the fingerprint the peer should now also trust. */
    data class Decision(val accepted: Boolean, val newFingerprint: String, val reason: String)

    /**
     * The peer's side: accept a handover only when it is signed by the key this machine already pinned.
     *
     * Pure on purpose - the pin, the clock and the handover are all arguments, so every refusal can be
     * pinned by a test instead of argued about.
     */
    fun accept(handover: String, pinnedFingerprint: String, nowMs: Long): Decision {
        val oldKey = text(handover, "oldPublicKey")
        val newKey = text(handover, "newPublicKey")
        val signature = text(handover, "signature")
        val issuedAt = number(handover, "issuedAt")
        val notAfter = number(handover, "notAfter")
        val nonce = text(handover, "nonce")
        if (oldKey.isEmpty() || newKey.isEmpty() || signature.isEmpty() || issuedAt == 0L) {
            return Decision(false, "", "incomplete_handover")
        }

        // The pin is the trust anchor: the key in the handover has to be the key the peer already holds, not
        // a key the handover says is the old one.
        val oldFingerprint = fingerprintOf(oldKey)
        if (!oldFingerprint.equals(pinnedFingerprint.trim().lowercase(), ignoreCase = true)) {
            return Decision(false, "", "not_the_pinned_key")
        }
        val text = statement(oldKey, newKey, issuedAt, notAfter, nonce)
        if (!verify(oldKey, text, signature)) return Decision(false, "", "bad_signature")
        if (nowMs > notAfter) return Decision(false, "", "expired")
        if (nowMs + SKEW_MS < issuedAt) return Decision(false, "", "not_yet_valid")
        return Decision(true, fingerprintOf(newKey), "")
    }

    /** Signature check against a public key the caller already trusts, by fingerprint. */
    fun verify(publicKeyHex: String, text: String, signatureHex: String): Boolean =
        try {
            val key = KeyFactory.getInstance("EC")
                .generatePublic(X509EncodedKeySpec(publicKeyHex.hexToBytes()))
            val verifier = Signature.getInstance("SHA256withECDSA")
            verifier.initVerify(key)
            verifier.update(text.toByteArray(Charsets.UTF_8))
            verifier.verify(signatureHex.hexToBytes())
        } catch (failure: Exception) {
            false
        }

    /** The answer to a peer that asked for the handover, or a refusal when this machine has no identity. */
    fun answer(): String {
        val current = identity ?: return "{\"ok\":false,\"error\":\"no_identity\"}"
        // The new key is generated on the host's side of the decision, so a peer asking for a handover never
        // causes one: this only hands over a rotation that already happened.
        val pending = pendingNewKey() ?: return "{\"ok\":false,\"error\":\"no_rotation_pending\"}"
        return "{\"ok\":true,\"handover\":" + quote(handover(current, pending.publicKeyHex, System.currentTimeMillis(), pending.nonce)) + "}"
    }

    data class Pending(val publicKeyHex: String, val nonce: String)

    /** A rotation is pending only when the host wrote one down. Nothing here invents a new key. */
    private fun pendingNewKey(): Pending? {
        val file = java.io.File(pendingFile())
        if (!file.exists()) return null
        return try {
            val text = file.readText()
            val key = text(text, "newPublicKey")
            val nonce = text(text, "nonce")
            if (key.isEmpty() || nonce.isEmpty()) null else Pending(key, nonce)
        } catch (failure: Exception) {
            null
        }
    }

    private fun pendingFile(): String =
        System.getenv("BRIDGE_OMNI_ROTATION_FILE") ?: "./omni-data/rotation-pending.json"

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

    private fun text(json: String, name: String): String {
        val marker = "\"" + name + "\":\""
        val at = json.indexOf(marker)
        if (at < 0) return ""
        val start = at + marker.length
        val end = json.indexOf('"', start)
        return if (end < 0) "" else json.substring(start, end)
    }

    private fun number(json: String, name: String): Long {
        val marker = "\"" + name + "\":"
        val at = json.indexOf(marker)
        if (at < 0) return 0
        var i = at + marker.length
        val start = i
        while (i < json.length && (json[i].isDigit() || json[i] == '-')) i++
        return if (i == start) 0 else json.substring(start, i).toLongOrNull() ?: 0
    }

    private fun String.hexToBytes(): ByteArray {
        val clean = this.trim()
        val out = ByteArray(clean.length / 2)
        for (i in out.indices) {
            out[i] = ((clean[i * 2].digitToInt(16) shl 4) or clean[i * 2 + 1].digitToInt(16)).toByte()
        }
        return out
    }

    private fun ByteArray.toHex(): String = joinToString("") { "%02x".format(it) }
}
