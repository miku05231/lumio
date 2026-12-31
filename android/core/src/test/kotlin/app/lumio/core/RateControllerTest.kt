package app.lumio.core

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The rate-control vectors in docs/ were written by the Windows implementation. */
class RateControllerTest {
    private fun load(name: String) = Json.parseObject(File(System.getProperty("lumio.docs"), name).readText())
    @Suppress("UNCHECKED_CAST") private fun JsonObject.items(key: String) = list(key).map { it as JsonObject }

    @Test fun vectorsAgreeWithWindows() {
        val runs = load("rate-vectors.json").items("runs")
        assertTrue("rate vectors cover at least 30 whole runs (found ${runs.size})", runs.size >= 30)
        var events = 0
        for (run in runs) {
            val maximum = run.int("maximumKbps")!!
            val automatic = run.bool("automatic")!!
            val c = RateController(maximum, automatic)
            assertEquals("${run.str("scene")} seed ${run.int("seed")}: starts at maximum", maximum, c.kbps)
            val list = run.items("events")
            assertEquals("whole run has 180 reports", 180, list.size)
            var n = 0
            for (ev in list) {
                n++
                val changed = c.onReport(RateController.Report(
                    ev.long("framesOk")!!, ev.long("framesLost")!!, ev.long("shardsLost")!!, ev.long("shardsTotal")!!,
                    ev.double("queueMs")!!, 0.0, ev.double("rttMs")!!,
                ))
                val at = "${run.str("scene")} seed ${run.int("seed")} event $n"
                assertEquals("$at: kbps", ev.int("kbps"), c.kbps)
                assertEquals("$at: fecPercent", ev.int("fecPercent"), c.fecPercent)
                assertEquals("$at: encoderKbps", ev.int("encoderKbps"), c.encoderKbps(false))
                assertEquals("$at: encoderKbps(audio)", ev.int("encoderAudioKbps"), c.encoderKbps(true))
                assertEquals("$at: changed", ev.bool("changed"), changed)
                events++
            }
        }
        println("Rate vectors: ${runs.size} runs, $events reports agree exactly with C#")
    }

    @Test fun manualKeepsChosenRateAndEncoderSharesBudget() {
        val c = RateController(4_500, false)
        assertEquals(4_500, c.kbps)
        repeat(10) {
            c.onReport(RateController.Report(40, 20, 500, 1000, 80.0, 30.0, 60.0))
            assertEquals("manual rate is exactly the chosen one", 4_500, c.kbps)
        }
        assertEquals(40, c.fecPercent)
        assertEquals(3_100, c.encoderKbps(true))
        assertEquals(3_214, c.encoderKbps(false))
        assertEquals(1_000, RateController.encoderFor(1_000, 40, true)) // never below 1 Mbit/s
        c.automatic = true
        assertEquals(4_500, c.kbps)
        c.maxKbps = 30_000
        assertEquals(30_000, c.kbps)
        assertEquals(30_000, c.maxKbps)
        assertEquals(30_000 * 100 / (100 + c.fecPercent), c.encoderKbps(false))
        c.maxKbps = 10
        assertEquals(2_000, c.kbps)
        c.automatic = false
        c.maxKbps = 100
        assertEquals(500, c.kbps)
    }

    @Test fun congestedCutsOnceAtATimeTowardsFloor() {
        val c = RateController(20_000)
        assertTrue(c.congested())
        assertEquals(16_000, c.kbps)
        repeat(10) { assertTrue(c.congested()) }
        assertEquals(2_000, c.kbps)
        assertFalse(c.congested())
        val manual = RateController(20_000, false)
        assertFalse(manual.congested())
        assertEquals(20_000, manual.kbps)
    }
}
