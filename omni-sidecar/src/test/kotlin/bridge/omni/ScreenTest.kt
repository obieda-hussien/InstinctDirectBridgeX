package bridge.omni

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The owner's decision about screenshots, pinned: a trusted partner may ask for one, the owner answers each
 * request, and a paired device may not ask at all. The refusal is the part worth testing - a capability that
 * leaks into the wrong tier is a screen that gets photographed without anyone being asked.
 */
class ScreenTest {

    @Test
    fun `a trusted partner may ask for a screenshot`() {
        assertTrue(Capabilities.forTier("trusted_partner").contains("desktop.screenshot"))
    }

    @Test
    fun `a paired device may not`() {
        assertFalse(Capabilities.forTier("paired").contains("desktop.screenshot"))
    }

    @Test
    fun `nothing else was widened with it`() {
        // The owner allowed one capability. Writes, command execution and file control stay out of every tier.
        val partner = Capabilities.forTier("trusted_partner")
        for (forbidden in listOf("desktop.shell", "desktop.exec", "filesystem.write", "desktop.control", "desktop.files")) {
            assertFalse(forbidden, partner.contains(forbidden))
        }
    }

    @Test
    fun `without a host to ask, the answer is no`() {
        val answer = Insight.screen(null, "peer-1")
        assertTrue(answer, answer.contains("\"ok\":false"))
        assertTrue(answer, answer.contains("no_host"))
    }

    @Test
    fun `a disconnect names the peer it means`() {
        val keys = listOf("aa11", "bb22", "bb22cc33")
        assertEquals(listOf("aa11"), peersToClose(keys, "AA11"))
        // A fingerprint as the dashboard shows it is often the short form, so a prefix has to match too.
        assertEquals(listOf("bb22", "bb22cc33"), peersToClose(keys, "bb22"))
        assertEquals(keys, peersToClose(keys, ""))
        assertEquals(emptyList<String>(), peersToClose(keys, "zz"))
    }
}
