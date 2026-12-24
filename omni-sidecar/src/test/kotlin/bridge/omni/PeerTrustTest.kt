package bridge.omni

import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.SessionTrustStore
import java.io.Closeable
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Moving the pins into the SDK's trust records. What matters: an upgrade keeps every pairing, a pin without a
 * peer id is counted and left alone rather than guessed at, and running the migration twice does not create a
 * second record.
 */
class PeerTrustTest {

    private class MemoryStore : SessionTrustStore {
        val records = mutableMapOf<String, PeerTrustRecord>()
        override fun get(peerId: String): PeerTrustRecord? = records[peerId]
        override fun put(record: PeerTrustRecord) { records[record.peerId] = record }
        override fun remove(peerId: String) { records.remove(peerId) }
        override fun all(): List<PeerTrustRecord> = records.values.toList()
        override fun onPeerChanged(peerId: String, callback: () -> Unit): Closeable = Closeable { }
    }

    private fun tempDir(): File = File.createTempFile("trust", "").let { file ->
        file.delete(); file.mkdirs(); file
    }

    @Test
    fun a_pin_with_a_peer_id_becomes_a_record_at_its_own_tier() {
        val dir = tempDir()
        val pins = File(dir, "pinned-fingerprints.txt")
        val pending = File(dir, "pending-peers.txt")
        pins.writeText("aa11\tpaired\nbb22\ttrusted_partner\n")
        pending.writeText("aa11\tpeer-a\tnow\tnow\t1\t123456\nbb22\tpeer-b\tnow\tnow\t1\t654321\n")

        val store = MemoryStore()
        val result = PeerTrust.migrate(pins, pending, store)

        assertEquals(2, result.written)
        assertEquals(0, result.skipped)
        assertEquals("paired", PeerTrust.tierOf(store.records["peer-a"]!!))
        assertEquals("trusted_partner", PeerTrust.tierOf(store.records["peer-b"]!!))
        assertTrue("the pin file is renamed, not deleted", File(dir, "pinned-fingerprints.txt.migrated").exists())
        assertTrue(!pins.exists())
    }

    @Test
    fun a_pin_with_no_peer_id_is_counted_and_left_in_the_file() {
        val dir = tempDir()
        val pins = File(dir, "pinned-fingerprints.txt")
        val pending = File(dir, "pending-peers.txt")
        pins.writeText("cc33\tpaired\n")
        pending.writeText("")

        val store = MemoryStore()
        val result = PeerTrust.migrate(pins, pending, store)

        assertEquals(0, result.written)
        assertEquals(1, result.skipped)
        assertTrue("nothing moved, so the file stays", pins.exists())
        assertNull(PeerTrust.findByFingerprint(store, "cc33"))
    }

    @Test
    fun running_it_again_does_not_make_a_second_record() {
        val dir = tempDir()
        val pins = File(dir, "pinned-fingerprints.txt")
        val pending = File(dir, "pending-peers.txt")
        pins.writeText("aa11\tpaired\n")
        pending.writeText("aa11\tpeer-a\tnow\tnow\t1\t\n")

        val store = MemoryStore()
        PeerTrust.migrate(pins, pending, store)
        // The file was renamed, so a second run has nothing to do; but a store that already holds the record
        // must also be a no-op if the file reappears (an owner restoring a backup, say).
        pins.writeText("aa11\tpaired\n")
        val second = PeerTrust.migrate(pins, pending, store)

        assertEquals(0, second.written)
        assertEquals(1, second.already)
        assertEquals(1, store.records.size)
    }

    @Test
    fun a_fingerprint_is_found_regardless_of_case() {
        val store = MemoryStore()
        store.put(
            PeerTrustRecord(
                peerId = "peer-a",
                publicKeySha256 = "AA11",
                trustLevel = com.omnilink.transport.TransportTrustLevel.TRUSTED,
                inboundCapabilities = PeerTrust.capabilitiesFor("paired")
            )
        )

        assertEquals("peer-a", PeerTrust.findByFingerprint(store, "aa11")?.peerId)
        assertNull(PeerTrust.findByFingerprint(store, "bb22"))
    }
}
