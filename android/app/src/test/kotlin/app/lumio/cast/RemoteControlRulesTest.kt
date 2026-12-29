package app.lumio.cast

import app.lumio.cast.service.TextInsert
import app.lumio.cast.session.RemotePointer
import app.lumio.core.PadButton
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class RemoteControlRulesTest {
    private val places = ArrayList<Pair<Double, Double>>()
    private val distances = ArrayList<Pair<Int, Int>>()
    private fun RemotePointer.move(dx: Float, dy: Float, ms: Long) = by(dx, dy, 1000, 500, ms, { u, v -> places += u to v }, { x, y -> distances += x to y })

    @Test fun thePointerIsWhereItIsDrawn() {
        val p = RemotePointer()
        p.move(100f, -50f, 0)
        assertEquals(0.6, places.last().first, 1e-6)
        assertEquals(0.4, places.last().second, 1e-6)
        p.shown(true, 500)
        p.move(5000f, 0f, 1000)
        assertEquals(1.0, places.last().first, 1e-6)
        assertEquals(p.u.toDouble(), places.last().first, 1e-6)
        assertTrue(distances.isEmpty())
        assertFalse(p.relative)
    }

    @Test fun aGameThatHidesThePointerGetsDistancesAtOnce() {
        val p = RemotePointer()
        p.shown(true, 0)
        assertTrue("a click goes to its place", p.click(1000))
        p.shown(false, 1100)
        assertTrue(p.relative)
        for (i in 1..10) p.move(0.4f, 0f, 1200L + i)
        assertTrue("a place would turn the view", places.isEmpty())
        assertEquals("small steps are not lost", 4, distances.sumOf { it.first })
        assertFalse(p.click(1300))
        p.shown(true, 5000)
        p.move(1f, 0f, 5100)
        assertEquals(1, places.size)
    }

    @Test fun aPointerOnAnotherScreenIsFetchedOnce() {
        val p = RemotePointer()
        p.shown(false, 0)
        p.move(1f, 0f, 1000)
        p.move(3f, 0f, 1010)
        assertEquals(1, places.size)
        assertEquals(1, distances.size)
        // Somebody at the other computer moved it away while nothing was done here.
        p.shown(true, 1100); p.shown(false, 60_000)
        p.move(1f, 0f, 61_000)
        assertEquals(2, places.size)
        p.reset()
        assertFalse(p.relative)
        assertTrue(p.click(62_000) && p.click(62_001))
    }

    @Test fun theDpadOfAControllerIsAnAxis() {
        assertEquals(0, PadRules.hat(0f, 0f))
        assertEquals(PadButton.LEFT or PadButton.UP, PadRules.hat(-1f, -1f))
        assertEquals(PadButton.RIGHT, PadRules.hat(1f, 0.1f))
        assertEquals(PadButton.DOWN, PadRules.hat(0f, 1f))
    }

    @Test fun rumbleKeepsItsStrength() {
        assertEquals(1, PadRules.amplitude(200))
        assertEquals(128, PadRules.amplitude(128 * 257))
        assertEquals(255, PadRules.amplitude(65535))
    }

    @Test fun textIsInsertedAndReplacesOnlyTheSelection() {
        assertEquals("abXc" to 3, TextInsert.at("abc", 2, 2, "X"))
        assertEquals("aXc" to 2, TextInsert.at("abc", 2, 1, "X"))
        assertEquals("abcX" to 4, TextInsert.at("abc", -1, -1, "X"))
        assertEquals("X" to 1, TextInsert.at("", 0, 0, "X"))
        assertEquals("abcX" to 4, TextInsert.at("abc", 9, 9, "X"))
    }
}
