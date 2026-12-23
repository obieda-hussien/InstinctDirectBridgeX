package bridge.omni

import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportMessageType
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The peer answers `desktop.tools` from the catalogue the host hands it, not from a list of its own. These
 * tests pin the three answers: a real catalogue is passed through, an empty one is a well-formed empty
 * answer, and ping is answered.
 */
class CapabilityCatalogTest {

    private fun message(capability: String) = TransportMessage(
        type = TransportMessageType.REQUEST,
        capability = capability,
        correlationId = "c-1",
        payload = "{}".toByteArray()
    )

    @Test
    fun `the hosts catalogue is what the phone receives`() {
        val catalog = """{"version":1,"capabilities":["desktop.status"],"tools":[{"name":"filesystem.read_text"}]}"""
        assertEquals(catalog, Capabilities.answer(message("desktop.tools"), catalog))
    }

    @Test
    fun `an empty catalogue is still a valid answer`() {
        val answer = Capabilities.answer(message("desktop.tools"), "")
        assertTrue(answer.contains("\"tools\":[]"))
    }

    @Test
    fun `ping is answered`() {
        assertTrue(Capabilities.answer(message("desktop.ping"), "").contains("pong"))
    }

    @Test
    fun `an unknown capability is refused by name`() {
        val answer = Capabilities.answer(message("desktop.rm_rf"), "")
        assertTrue(answer.contains("unknown_capability"))
    }
}
