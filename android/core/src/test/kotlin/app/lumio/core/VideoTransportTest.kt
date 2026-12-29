package app.lumio.core

import java.util.PriorityQueue
import java.util.Random
import java.util.zip.CRC32
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class VideoTransportTest {
    private val key = ByteArray(16) { it.toByte() }
    private val salt = byteArrayOf(1, 2, 3, 4)

    /** Sender and reassembler joined by a simulated network with its own clock. */
    private inner class Link(seed: Long, val loss: (Random) -> Boolean, val jitterUs: Int, val maxDatagram: Int = 1400, val duplicate: Double = 0.0) {
        inner class Packet(val at: Long, val order: Long, val data: ByteArray, val toViewer: Boolean) : Comparable<Packet> {
            override fun compareTo(other: Packet) = compareValuesBy(this, other, { it.at }, { it.order })
        }
        val random = Random(seed)
        val queue = PriorityQueue<Packet>()
        var now = 1_000_000L
        var order = 0L
        var wireFree = 0L
        val oneWayUs = 2_000L
        val opener = DatagramOpener(key, salt, 0, 7)
        val nackSealer = DatagramSealer(key, salt, Wire.NACK, 1, 7)
        val nackOpener = DatagramOpener(key, salt, 1, 7)
        var wantKey = true
        var idrs = 0
        var delivered = 0
        var lastCounter = -1
        var lastIndex = -1
        val latency = ArrayList<Long>()
        val sentAt = HashMap<Int, Long>()

        fun post(data: ByteArray, length: Int, toViewer: Boolean) {
            if (loss(random)) return
            // 11 us per datagram is a line of 1 Gbit/s.
            wireFree = maxOf(wireFree, now) + if (toViewer) 11 else 0
            val at = wireFree + oneWayUs + if (jitterUs > 0) random.nextInt(jitterUs) else 0
            queue.add(Packet(at, order++, data.copyOf(length), toViewer))
            if (random.nextDouble() < duplicate) queue.add(Packet(at + 500, order++, data.copyOf(length), toViewer))
        }

        val sender = VideoSender(key, salt, 7, maxDatagram, pause = { }) { d, n -> post(d, n, true) }
        val reassembler = VideoReassembler(object : VideoReassembler.Output {
            override fun onFrame(frame: CompletedFrame) {
                val crc = CRC32().apply { update(frame.data, 12, frame.size - 12) }.value.toInt()
                assertEquals("content", frame.data.u32(8), crc)
                val counter = frame.data.u32(0)
                val reference = frame.data.u32(4)
                assertTrue("order", frame.index > lastIndex)
                if (!frame.keyFrame) assertEquals("reference is missing", lastCounter, reference)
                lastCounter = counter
                lastIndex = frame.index
                delivered++
                latency += now - sentAt[frame.index]!!
            }
            override fun onNack(payload: ByteArray, length: Int) {
                val out = ByteArray(1500)
                post(out, nackSealer.seal(payload, 0, length, out), false)
            }
            override fun onKeyFrameNeeded(lastGood: Int) { wantKey = true; idrs++ }
        }).also { it.rttUs = 2 * oneWayUs }

        fun advanceTo(end: Long) {
            val out = ByteArray(2048)
            while (true) {
                val tick = now - now % 2000 + 2000
                val p = queue.peek()
                if (p != null && p.at <= minOf(tick, end)) {
                    queue.poll()
                    now = maxOf(now, p.at)
                    if (p.toViewer) {
                        val n = opener.open(p.data, p.data.size, out)
                        if (n >= 0) reassembler.onPayload(out, n, now)
                    } else {
                        val n = nackOpener.open(p.data, p.data.size, out)
                        if (n >= 0) sender.retransmit(out, n)
                    }
                } else if (tick <= end) {
                    now = tick
                    reassembler.tick(now)
                } else { now = end; return }
            }
        }

        fun run(frames: Int, sizes: (Int) -> Int = { 20_000 + random.nextInt(30_000) }) {
            for (i in 0 until frames) {
                val isKey = wantKey
                wantKey = false
                val size = if (isKey) sizes(i) * 4 else sizes(i)
                val f = ByteArray(maxOf(size, 13)).also(random::nextBytes)
                f.putU32(0, i)
                f.putU32(4, i - 1)
                f.putU32(8, CRC32().apply { update(f, 12, f.size - 12) }.value.toInt())
                val index = sender.send(f, 0, f.size, isKey, now - 3000, now)
                sentAt[index] = now
                advanceTo(now + 16_667)
            }
            advanceTo(now + 300_000)
        }
    }

    @Test fun cleanLinkDeliversEverything() {
        val l = Link(1, { false }, 0)
        l.run(600)
        assertEquals(600, l.delivered)
        assertEquals(0, l.reassembler.nacksSent)
        assertEquals(0, l.idrs)
    }

    @Test fun reorderingAndDuplicatesAreHarmless() {
        val l = Link(2, { false }, 900, duplicate = 0.05)
        l.run(600)
        assertEquals(600, l.delivered)
        assertEquals(0, l.idrs)
    }

    @Test fun lossIsRepaired() {
        for ((p, least) in listOf(0.01 to 0.999, 0.03 to 0.995, 0.08 to 0.97)) {
            val l = Link(3, { it.nextDouble() < p }, 300)
            l.run(3000)
            val share = l.delivered / 3000.0
            val sorted = l.latency.sorted()
            println("loss ${p * 100}%: delivered ${"%.4f".format(share)}, idr ${l.idrs}, repaired by fec ${l.reassembler.recovered}, resent ${l.sender.retransmitted}, p50 ${sorted[sorted.size / 2]} us, p99 ${sorted[sorted.size * 99 / 100]} us")
            assertTrue("loss $p delivered $share", share >= least)
        }
    }

    @Test fun burstsRecover() {
        // Gilbert model: long good phases, then bursts in which three quarters are lost.
        var bad = false
        val l = Link(4, { r -> bad = if (bad) r.nextDouble() > 0.05 else r.nextDouble() < 0.002; bad && r.nextDouble() < 0.75 }, 200)
        l.sender.fecPercent = 20
        l.run(3000)
        println("bursts: delivered ${l.delivered} of 3000, idr ${l.idrs}")
        assertTrue(l.delivered > 2800)
    }

    @Test fun outageEndsWithKeyFrame() {
        var out = false
        val l = Link(5, { out }, 0)
        l.run(60)
        out = true
        l.run(90)
        out = false
        val before = l.delivered
        l.run(120)
        assertTrue("goes on after an outage: ${l.delivered - before}", l.delivered - before >= 110)
    }

    @Test fun sizesFromOneByteToSeveralBlocks() {
        val sizes = intArrayOf(13, 1354, 1355, 2708, 216_640, 216_641, 700_000, 1_500_000)
        val l = Link(6, { it.nextDouble() < 0.02 }, 100)
        l.run(80) { sizes[it % sizes.size] }
        println("mixed sizes: ${l.delivered} of 80")
        assertTrue(l.delivered >= 70)
        val small = Link(7, { it.nextDouble() < 0.02 }, 100, maxDatagram = 700)
        small.run(200)
        assertTrue(small.delivered >= 195)
    }

    @Test fun hostilePayloadsDoNothing() {
        val r = Random(8)
        var frames = 0
        val re = VideoReassembler(object : VideoReassembler.Output {
            override fun onFrame(frame: CompletedFrame) { frames++ }
            override fun onNack(payload: ByteArray, length: Int) {}
            override fun onKeyFrameNeeded(lastGood: Int) {}
        })
        // Real payloads with a few changed header bytes reach much deeper than noise does.
        val payloads = ArrayList<ByteArray>()
        val open = DatagramOpener(key, salt, 0, 7)
        val s = VideoSender(key, salt, 7, 1400, pause = { }) { d, n -> val o = ByteArray(2048); val c = open.open(d, n, o); if (c >= 0) payloads += o.copyOf(c) }
        repeat(30) { s.send(ByteArray(300_000), 0, 300_000 - it * 999, it % 7 == 0, 0, it * 16_000L) }
        var t = 0L
        repeat(200_000) {
            val p = if (it % 3 == 0) ByteArray(r.nextInt(60)).also(r::nextBytes) else payloads[r.nextInt(payloads.size)].clone()
            if (it % 3 == 1 && p.size > 22) repeat(1 + r.nextInt(3)) { p[r.nextInt(22)] = r.nextInt().toByte() }
            re.onPayload(p, p.size, t)
            if (it % 50 == 0) re.tick(t)
            t += r.nextInt(200)
        }
        println("hostile payloads: ${re.malformed} refused, $frames frames")
        assertTrue(re.malformed > 60_000)
        repeat(2000) {
            val b = ByteArray(r.nextInt(300)).also(r::nextBytes)
            if (b.size > 6) b.putU32(0, r.nextInt(30))
            s.retransmit(b, b.size)
        }
    }

    @Test fun throughput() {
        var bytes = 0L
        val open = DatagramOpener(key, salt, 0, 7)
        val out = ByteArray(2048)
        var n = 0
        val re = VideoReassembler(object : VideoReassembler.Output {
            override fun onFrame(frame: CompletedFrame) { n++ }
            override fun onNack(payload: ByteArray, length: Int) {}
            override fun onKeyFrameNeeded(lastGood: Int) {}
        })
        var lost = 0
        val s = VideoSender(key, salt, 7, 1400, pause = { }) { d, l ->
            bytes += l
            if (++lost % 40 != 0) { val c = open.open(d, l, out); re.onPayload(out, c, bytes) }
        }
        val f = ByteArray(100_000)
        repeat(300) { s.send(f, 0, f.size, it == 0, 0, it * 16_000L) }
        bytes = 0
        val start = System.nanoTime()
        repeat(1500) { s.send(f, 0, f.size, false, 0, (300 + it) * 16_000L) }
        val mbps = bytes * 8 / 1e6 / ((System.nanoTime() - start) / 1e9)
        println("seal + open + fec + reassembly on one thread: ${mbps.toInt()} Mbit/s")
        assertEquals(1800, n)
        assertTrue(mbps > 200)
    }
}
