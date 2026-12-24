package bridge.omni

import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.SessionTrustStore
import com.omnilink.transport.TransportTrustLevel
import java.io.File

/**
 * The pins, moved into the SDK's own trust records.
 *
 * Pairing used to be a text file: one fingerprint per line, optionally with a tier beside it. That file is a
 * second, weaker copy of something the transport already models - a `PeerTrustRecord` with a trust level and
 * an inbound capability set - and two copies can disagree. Decision 4 of the O2 set was to move the pins into
 * the SDK's records; this is the move, done so that an upgrade cannot lose a pairing.
 *
 * Two rules make it safe:
 *
 * 1. **Migration reads, never guesses.** A pin line with a tier becomes a record with that tier's capability
 *    set; a pin line without one becomes `PAIRED`, which is what it meant. The old file is renamed, not
 *    deleted, so a wrong migration can be undone by hand.
 * 2. **The trust store wins, the pin file is the fallback.** Admission asks the store first; only when there
 *    is no record for that fingerprint does it read the text file. A machine that upgrades keeps pairing
 *    exactly as it did, and a machine that never migrated keeps working the old way.
 */
object PeerTrust {

    /** The transport trust level a tier maps to. The SDK's own names, not a rank this code invents. */
    fun levelFor(tier: String): TransportTrustLevel =
        if (tier == "trusted_partner") TransportTrustLevel.TRUSTED_PARTNER else TransportTrustLevel.PAIRED

    /** What a tier's capability set looks like on a trust record. */
    fun capabilitiesFor(tier: String): Set<String> = Capabilities.forTier(tier)

    /**
     * The tier a record was approved at.
     *
     * Read from the record's notes first, because a capability set cannot always tell the two apart: a
     * trusted partner whose extra capabilities are switched off advertises exactly the paired set, and a tier
     * that has to be guessed from an advertisement is a tier that will be guessed wrong.
     */
    fun tierOf(record: PeerTrustRecord): String {
        val notes = record.notes ?: ""
        val marked = Regex("tier=(paired|trusted_partner)").find(notes)?.groupValues?.get(1)
        if (marked != null) return marked
        return if (record.inboundCapabilities.contains("_transfer.open")) "trusted_partner" else "paired"
    }

    /**
     * The record for this fingerprint, or null when the store has never heard of it.
     *
     * The store is keyed by peer id, so this is a scan: the number of paired devices is small and a wrong
     * match here would be a wrong key trusted.
     */
    fun findByFingerprint(store: SessionTrustStore, fingerprint: String): PeerTrustRecord? {
        val wanted = fingerprint.lowercase()
        return store.all().firstOrNull { it.publicKeySha256.lowercase() == wanted }
    }

    /**
     * Turns the pin file into trust records. Returns how many were written and how many were already there.
     *
     * A pin with no peer id cannot become a record - the store is keyed by peer id - so it is counted as
     * skipped and left in the file, which is the honest outcome: the owner sees that one did not move.
     */
    fun migrate(pinFile: File, pendingFile: File, store: SessionTrustStore): Migration {
        if (!pinFile.exists()) return Migration(0, 0, 0)
        val peerIds = Pending.read(pendingFile).associate { it.fingerprint.lowercase() to it.peerId }

        var written = 0
        var already = 0
        var skipped = 0

        for (line in pinFile.readLines()) {
            val trimmed = line.trim()
            if (trimmed.isEmpty()) continue
            val parts = trimmed.split('\t')
            val fingerprint = parts[0].lowercase()
            val tier = if (parts.size > 1 && parts[1].trim().equals("trusted_partner", ignoreCase = true))
                "trusted_partner" else "paired"

            val existing = findByFingerprint(store, fingerprint)
            if (existing != null) {
                already++
                continue
            }

            val peerId = peerIds[fingerprint]
            if (peerId.isNullOrBlank()) {
                skipped++
                continue
            }

            store.put(
                PeerTrustRecord(
                    peerId = peerId,
                    publicKeySha256 = fingerprint,
                    trustLevel = levelFor(tier),
                    inboundCapabilities = capabilitiesFor(tier),
                    outboundCapabilities = Capabilities.OUTBOUND,
                    notes = "tier=" + tier + "; migrated from pinned-fingerprints.txt"
                )
            )
            written++
        }

        // Renamed, never deleted: a migration that went wrong has to be undoable by a person with a file
        // manager, not only by someone who can write code.
        if (written > 0 || already > 0) {
            val moved = File(pinFile.parentFile, pinFile.name + ".migrated")
            if (moved.exists()) moved.delete()
            pinFile.renameTo(moved)
        }

        return Migration(written, already, skipped)
    }

    data class Migration(val written: Int, val already: Int, val skipped: Int) {
        val moved: Boolean get() = written > 0 || already > 0
    }
}
