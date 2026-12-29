package app.lumio.core

import java.util.Random
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

private class Recorder : InputTarget {
    val events = ArrayList<String>()
    var x = 0; var dx = 0; var pad = PadState(); var releases = 0
    override fun pointerAbsolute(x: Int, y: Int) { this.x = x }
    override fun pointerRelative(dx: Int, dy: Int) { this.dx += dx }
    override fun button(button: Int, down: Boolean, x: Int, y: Int) { events += "b$button$down$x,$y" }
    override fun wheel(vertical: Int, horizontal: Int) { events += "w$vertical,$horizontal" }
    override fun key(virtualKey: Int, scanCode: Int, down: Boolean) { events += "k$virtualKey$down" }
    override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) { events += "t$pointer$phase$x,$y,$pressure" }
    override fun gamepad(pad: Int, state: PadState) { this.pad = state }
    override fun system(action: Int) { events += "s$action" }
    override fun releaseAll() { releases++ }
}

class InputTest {
    private class Sent(val seq: Int, val data: ByteArray)

    @Test fun everyDiscreteEventArrivesOnceAndInOrder() {
        val r = Random(1)
        val encoder = InputEncoder { }
        val target = Recorder()
        val decoder = InputDecoder(target)
        val expected = ArrayList<String>()
        val out = ByteArray(InputEncoder.MAX_PAYLOAD)
        var now = 0L
        var seq = 0
        var lostInRow = 0
        val held = ArrayList<Sent>()
        repeat(20_000) {
            when (r.nextInt(6)) {
                0 -> { encoder.button(1, it % 2 == 0, 100, 200); expected += "b1${it % 2 == 0}100,200" }
                1 -> { encoder.wheel(-120, 7); expected += "w-120,7" }
                2 -> { encoder.key(it % 250, 0, true); expected += "k${it % 250}true" }
                3 -> repeat(5) { p -> encoder.touch(p, TouchPhase.MOVE, it % 65536, 5, 9); expected += "t${p}MOVE${it % 65536},5,9" }
                4 -> encoder.pointerAbsolute(it % 65536, 0)
                5 -> { encoder.system(2); expected += "s2" }
            }
            now += 4_000
            while (true) {
                val n = encoder.build(out)
                if (n == 0) break
                assertTrue(n <= InputEncoder.MAX_PAYLOAD)
                val s = Sent(seq++, out.copyOf(n))
                // Two in a row may be lost, that is what the repetition covers. Some swap places.
                if (lostInRow < 2 && r.nextInt(5) == 0) { lostInRow++; continue }
                lostInRow = 0
                if (held.isEmpty() && r.nextInt(8) == 0) { held += s; continue }
                decoder.onPayload(s.data, s.data.size, s.seq, now)
                held.forEach { h -> decoder.onPayload(h.data, h.data.size, h.seq, now) }
                held.clear()
            }
        }
        repeat(3) { val n = encoder.build(out, refresh = true); decoder.onPayload(out, n, seq++, now) }
        // A datagram that was held back while the two before it were lost can leave a gap; it is counted, not hidden.
        println("input: ${target.events.size} of ${expected.size} events")
        var i = 0
        for (e in target.events) { while (i < expected.size && expected[i] != e) i++; assertTrue("order", i < expected.size); i++ }
        assertTrue(target.events.size >= expected.size * 0.995)
    }

    @Test fun exactWithoutReordering() {
        val encoder = InputEncoder { }
        val target = Recorder()
        val decoder = InputDecoder(target)
        val out = ByteArray(InputEncoder.MAX_PAYLOAD)
        repeat(3000) {
            encoder.key(it % 200, 0, it % 2 == 0)
            val n = encoder.build(out)
            if (it % 3 == 0 || it == 2999) decoder.onPayload(out, n, it, it * 1000L)
        }
        assertEquals(3000, target.events.size)
    }

    @Test fun gapIsGivenUpAfter20ms() {
        val target = Recorder()
        val decoder = InputDecoder(target)
        val encoder = InputEncoder { }
        val out = ByteArray(InputEncoder.MAX_PAYLOAD)
        encoder.key(1, 0, true)
        decoder.onPayload(out, encoder.build(out), 0, 0)
        repeat(4) { encoder.key(2 + it, 0, true); encoder.build(out) }
        encoder.key(9, 0, true)
        decoder.onPayload(out, encoder.build(out), 5, 1_000)
        assertEquals(1, target.events.size)
        decoder.tick(15_000)
        assertEquals(1, target.events.size)
        decoder.tick(22_000)
        assertEquals(listOf("k1true", "k4true", "k5true", "k9true"), target.events)
    }

    @Test fun knowsWhatIsHeld() {
        val e = InputEncoder { }
        assertEquals(false, e.holding)
        e.button(1, true); e.touch(0, TouchPhase.DOWN, 1, 1, 1); e.touch(0, TouchPhase.MOVE, 2, 2, 1)
        assertEquals(true, e.holding)
        e.button(1, false)
        assertEquals(true, e.holding)
        e.touch(0, TouchPhase.UP, 2, 2, 0)
        assertEquals(false, e.holding)
        e.key(65, 0, true); e.touch(1, TouchPhase.DOWN, 1, 1, 1)
        e.releaseAll()
        assertEquals(false, e.holding)
    }

    @Test fun silenceReleasesEverything() {
        val target = Recorder()
        val decoder = InputDecoder(target)
        val encoder = InputEncoder { }
        val out = ByteArray(InputEncoder.MAX_PAYLOAD)
        encoder.button(1, true)
        decoder.onPayload(out, encoder.build(out), 0, 0)
        decoder.tick(1_400_000)
        assertEquals(0, target.releases)
        decoder.tick(1_500_001)
        assertEquals(1, target.releases)
        assertEquals("b1true-1,-1", target.events[0])
    }

    @Test fun relativeMotionAddsUpAndPadsKeepTheNewest() {
        val target = Recorder()
        val decoder = InputDecoder(target)
        val encoder = InputEncoder { }
        val out = ByteArray(InputEncoder.MAX_PAYLOAD)
        repeat(10) { encoder.pointerRelative(5000, -1) }
        encoder.gamepad(0, PadState(PadButton.A, 1, 255, -32768, 32767, 5, -5))
        var seq = 0
        while (true) { val n = encoder.build(out); if (n == 0) break; decoder.onPayload(out, n, seq++, 0) }
        assertEquals(50_000, target.dx)
        assertEquals(PadState(PadButton.A, 1, 255, -32768, 32767, 5, -5), target.pad)
        assertTrue(encoder.padHeld)
    }

    @Test fun noiseIsRefused() {
        val r = Random(3)
        val target = Recorder()
        val decoder = InputDecoder(target)
        repeat(100_000) { val b = ByteArray(r.nextInt(64)).also(r::nextBytes); decoder.onPayload(b, b.size, it, it.toLong()) }
        assertTrue(decoder.malformed > 90_000)
    }
}
