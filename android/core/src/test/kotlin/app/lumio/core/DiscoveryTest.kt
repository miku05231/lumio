package app.lumio.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class DiscoveryTest {
    private val fp = "ab".repeat(32)
    private val from = InetAddress.getByAddress(byteArrayOf(10, 0, 0, 7))
    private fun word(busy: Boolean) = Json.parseObject(
        """{"m":"lumio","v":1,"t":"here","id":"${Identity.deviceId(fp)}","fp":"$fp","name":"PC","kind":"pc","port":47831,"host":true,"busy":$busy}""")

    @Test fun aDeviceIsFreeTheMomentOurSessionWithItEnds() {
        var changes = 0
        val discovery = Discovery({ mapOf("fp" to "cd".repeat(32)) }, 0) { changes++ }
        discovery.hear(word(true), from)
        assertTrue(discovery.devices().single().busy)
        discovery.free(fp)
        assertFalse(discovery.devices().single().busy)
        assertEquals(1, changes)
        // Its own word says the same: nothing new. Somebody else who uses it makes it busy again.
        discovery.hear(word(false), from)
        assertEquals(1, changes)
        discovery.hear(word(true), from)
        assertTrue(discovery.devices().single().busy)
        assertEquals(2, changes)
        discovery.free("ef".repeat(32))
        assertEquals(1, discovery.devices().size)
    }
}
