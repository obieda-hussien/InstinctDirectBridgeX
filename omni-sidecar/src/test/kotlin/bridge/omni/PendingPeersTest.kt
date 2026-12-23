package bridge.omni

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The file the owner's decision is made from.
 *
 * A peer that is not pinned is recorded here and refused; nothing in this path writes a pin. The format is
 * tab separated and public - fingerprints and peer ids - because the bridge reads it without a parser and
 * the owner can read it without a tool.
 */
class PendingPeersTest {

    private fun tempFile(): File = File.createTempFile("pending-peers", ".txt").also { it.delete() }

    @Test
    fun `an unknown peer is recorded once and counted`() {
        val file = tempFile()
        try {
            Pending.record(file, "phone-1", "ABC123")
            Pending.record(file, "phone-1", "abc123")

            val entries = Pending.read(file)
            assertEquals(1, entries.size)
            assertEquals("abc123", entries[0].fingerprint)
            assertEquals("phone-1", entries[0].peerId)
            assertEquals(2, entries[0].attempts)
        } finally {
            file.delete()
        }
    }

    @Test
    fun `a second peer is its own line, and forgetting one keeps the other`() {
        val file = tempFile()
        try {
            Pending.record(file, "phone-1", "aaa")
            Pending.record(file, "phone-2", "bbb")
            assertEquals(2, Pending.read(file).size)

            Pending.forget(file, "AAA")
            val remaining = Pending.read(file)
            assertEquals(1, remaining.size)
            assertEquals("bbb", remaining[0].fingerprint)
        } finally {
            file.delete()
        }
    }

    @Test
    fun `a peer id cannot break the line format`() {
        val file = tempFile()
        try {
            Pending.record(file, "phone\twith\ttabs", "ccc")
            val entries = Pending.read(file)
            assertEquals(1, entries.size)
            assertTrue(entries[0].peerId.none { it == '\t' })
        } finally {
            file.delete()
        }
    }

    @Test
    fun `nothing here pins anything`() {
        val directory = File.createTempFile("omni-pins", "").let { it.delete(); it.mkdirs(); it }
        try {
            Pending.record(File(directory, "pending-peers.txt"), "phone-1", "ddd")
            assertTrue("a pending peer must not create a pin file",
                !File(directory, "pinned-fingerprints.txt").exists())
        } finally {
            directory.deleteRecursively()
        }
    }
}
