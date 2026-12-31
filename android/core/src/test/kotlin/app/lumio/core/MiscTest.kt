package app.lumio.core

import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.nio.file.Files
import java.security.Provider
import java.util.Random
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.math.PI
import kotlin.math.sin
import kotlin.math.sqrt
import org.conscrypt.Conscrypt
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class MiscTest {
    private fun folder(): File = Files.createTempDirectory("lumio").toFile().also { it.deleteOnExit() }

    @Test fun json() {
        val v = mapOf("a" to 1L, "b" to listOf(true, null, "x\"\\\n\u0001流光😀"), "c" to mapOf("d" to -2.5), "e" to "")
        assertEquals(v, Json.parse(Json.write(v)))
        for (bad in listOf("", "{", "{\"a\":}", "[1,]", "{\"a\":1}x", "\"\u0001\"", "nul", "[".repeat(100), "-", "{\"a\" 1}", "\"\\u12\"", "\"\\x\""))
            assertTrue(bad, runCatching { Json.parse(bad) }.exceptionOrNull() is Json.ParseException)
        val r = Random(1)
        val base = Json.write(v)
        repeat(50_000) {
            val c = base.toCharArray()
            repeat(3) { c[r.nextInt(c.size)] = (r.nextInt(96) + 32).toChar() }
            val e = runCatching { Json.parse(String(c)) }.exceptionOrNull()
            assertTrue("$e", e == null || e is Json.ParseException)
        }
    }

    @Test fun identityIsStableAndUnique() {
        val dir = folder()
        val a = Identity.loadOrCreate(dir)
        val b = Identity.loadOrCreate(dir)
        assertEquals(a.fingerprint, b.fingerprint)
        assertNotEquals(a.fingerprint, Identity.create().fingerprint)
        assertTrue(Regex("LM-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}").matches(a.deviceId))
        b.certificate.verify(b.certificate.publicKey)
        b.certificate.checkValidity()
    }

    @Test fun trustStoreSurvivesRestart() {
        val file = File(folder(), "devices.json")
        val fp = Identity.create().fingerprint
        TrustStore(file).put(KnownDevice(fp, "书房 \"电脑\"", alias = "书房", mac = "aa:bb:cc:dd:ee:ff"))
        val again = TrustStore(file)
        assertTrue(again.isTrusted(fp))
        assertEquals("书房", again[fp]!!.alias)
        again.remove(fp)
        assertFalse(TrustStore(file).isTrusted(fp))
        file.writeText("{ broken")
        assertEquals(0, TrustStore(file).all().size)
    }

    /** SunJSSE and Conscrypt, the provider of Android, in all combinations, with both certificates seen. */
    @Test fun tlsWithClientCertificates() {
        val providers: List<Provider?> = listOf(null, Conscrypt.newProvider())
        for (sp in providers) for (cp in providers) {
            val host = Identity.create()
            val viewer = Identity.create()
            ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
                val serverSide = LinkedBlockingQueue<Any>()
                Thread {
                    try {
                        serverSide.put(ControlConnection(Tls(host, sp).accept(listener.accept()), "s"))
                    } catch (e: Exception) { serverSide.put(e) }
                }.start()
                val c = ControlConnection(Tls(viewer, cp).connect(InetAddress.getLoopbackAddress(), listener.localPort), "c")
                val s = serverSide.poll(10, TimeUnit.SECONDS)
                assertTrue("$s", s is ControlConnection)
                s as ControlConnection
                assertEquals("TLSv1.3", c.protocol)
                assertEquals(host.fingerprint, c.peerFingerprintHex)
                assertEquals(viewer.fingerprint, s.peerFingerprintHex)
                val got = LinkedBlockingQueue<JsonObject>()
                val binary = LinkedBlockingQueue<Int>()
                val closed = LinkedBlockingQueue<String>()
                c.trusted = true
                s.trusted = true
                s.start(object : ControlConnection.Listener {
                    override fun onMessage(message: JsonObject) { got.put(message) }
                    override fun onBinary(transferId: Long, offset: Long, data: ByteArray, at: Int, length: Int) { assertEquals(77, offset); binary.put(length) }
                    override fun onClosed(reason: String) { closed.put(reason) }
                })
                c.start(object : ControlConnection.Listener {
                    override fun onMessage(message: JsonObject) {}
                    override fun onClosed(reason: String) {}
                })
                c.send("x", "text" to "流光")
                assertEquals("流光", got.poll(5, TimeUnit.SECONDS)!!.str("text"))
                c.sendBinary(1, 77, ByteArray(ControlConnection.BINARY_ROOM + 200_000), 200_000)
                assertEquals(200_000, binary.poll(5, TimeUnit.SECONDS))
                c.finish()
                assertTrue(closed.poll(5, TimeUnit.SECONDS) != null)
            }
            println("TLS server ${sp?.name ?: "SunJSSE"}, client ${cp?.name ?: "SunJSSE"}: ok")
        }
    }

    @Test fun fileNames() {
        assertEquals("passwd", FileNames.clean("../../etc/passwd"))
        assertEquals("a.txt", FileNames.clean("C:\\Users\\x\\a.txt"))
        assertEquals("file", FileNames.clean(".."))
        assertEquals("_con.txt", FileNames.clean("con.txt"))
        assertEquals("a_b", FileNames.clean("a:b. "))
        assertTrue(FileNames.clean("流".repeat(300) + ".mp4").let { it.toByteArray().size <= 200 && it.endsWith(".mp4") })
        val taken = setOf("a.txt", "a (2).txt")
        assertEquals("a (3).txt", FileNames.unique("a.txt") { it in taken })
    }

    @Test fun targets() {
        assertEquals("192.168.1.5" to 47831, LumioNode.parseTarget(" 192.168.1.5 "))
        assertEquals("192.168.1.5" to 5000, LumioNode.parseTarget("192.168.1.5：5000"))
        assertEquals("pc-1.local" to 47831, LumioNode.parseTarget("pc-1.local"))
        for (bad in listOf("", "1.2.3", "300.1.1.1", "1.2.3.4:0", "1.2.3.4:99999", "a b")) assertNull(bad, LumioNode.parseTarget(bad))
    }

    @Test fun wakePacket() {
        val mac = WakeOnLan.parse("AA-bb:cc:dd:ee:ff".replace('-', ':'))!!
        val p = WakeOnLan.packet(mac)
        assertEquals(102, p.size)
        assertEquals("ffffffffffff" + "aabbccddeeff".repeat(16), p.toHex())
        assertNull(WakeOnLan.parse("00:00:00:00:00:00"))
        assertNull(WakeOnLan.parse("nonsense"))
    }

    @Test fun refusalsBlockForAMinute() {
        var t = 0L
        val g = PairingGate { t }
        repeat(2) { g.refused("a") }
        assertFalse(g.isBlocked("a"))
        g.refused("a")
        assertTrue(g.isBlocked("a"))
        assertFalse(g.isBlocked("b"))
        t = 60_001
        assertFalse(g.isBlocked("a"))
        assertTrue(g.enter()); assertFalse(g.enter()); g.leave(); assertTrue(g.enter())
    }

    @Test fun rateFollowsTheNetwork() {
        val c = RateController(20_000)
        // 1500 packets are 17 of the 20 Mbps: the link is in use, so what is lost says something about it.
        fun report(lost: Long, shards: Long = 0, queue: Double = 1.0) = c.onReport(RateController.Report(60 - lost, lost, shards, 1500, queue, 3.0, 4.0))
        report(6)
        assertEquals(16_000, c.kbps)
        repeat(30) { report(20) }
        assertEquals(2_000, c.kbps)
        repeat(400) { report(0) }
        assertEquals(20_000, c.kbps)
        report(0, shards = 150)
        assertEquals(35, c.fecPercent)
        repeat(60) { report(0) }
        assertEquals(5, c.fecPercent)
        // The wait for the display of the viewer says nothing about the network: 120 pictures a second on a 60 Hz monitor always wait.
        repeat(20) { report(0, queue = 20.0); report(0, queue = 30.0) }
        assertEquals(20_000, c.kbps)
        assertTrue(c.encoderKbps(true) * 105 / 100 + 160 <= 20_010)
        // 1080p60 HEVC
        assertEquals(8_709, automaticBitrateKbps(VideoCodec.HEVC, 1920, 1080, 60))
    }

    @Test fun audioSurvivesJitterAndLoss() {
        val r = Random(5)
        for ((loss, jitterMs) in listOf(0.0 to 0, 0.0 to 25, 0.05 to 10)) {
            val encoder = OpusPacketEncoder()
            val receiver = AudioReceiver()
            val pcm = ShortArray(AUDIO_FRAME * 2)
            val opus = ByteArray(1500)
            class P(val at: Long, val seq: Int, val data: ByteArray)
            val net = java.util.PriorityQueue<P>(compareBy { it.at })
            var phase = 0.0
            val out = ShortArray(AudioReceiver.MAX_OUT * 2)
            val heard = ArrayList<Short>()
            var played = 0.0
            var wallMs = 0
            while (wallMs < 20_000) {
                if (wallMs % 10 == 0) {
                    for (i in 0 until AUDIO_FRAME) {
                        val v = (sin(phase) * 12_000).toInt().toShort()
                        phase += 2 * PI * 440 / AUDIO_RATE
                        pcm[i * 2] = v; pcm[i * 2 + 1] = v
                    }
                    val n = encoder.encode(pcm, 0, opus, 4)
                    val seq = wallMs / 10
                    if (r.nextDouble() >= loss) net.add(P(wallMs * 1000L + r.nextInt(jitterMs * 1000 + 1), seq, opus.copyOf(n + 4)))
                }
                while (net.isNotEmpty() && net.peek().at <= wallMs * 1000L) { val p = net.poll(); receiver.onPayload(p.data, p.data.size, p.seq, p.at) }
                while (played <= wallMs) {
                    val n = receiver.next(out, 20.0)
                    assertTrue(n > 0)
                    if (wallMs > 2000) for (i in 0 until n) heard += out[i * 2]
                    played += n * 1000.0 / AUDIO_RATE
                }
                wallMs++
            }
            val rms = sqrt(heard.sumOf { it.toDouble() * it } / heard.size)
            // How much of the signal is still the 440 Hz tone, in windows of 50 ms.
            var tone = 0.0
            val w = 2400
            var windows = 0
            for (s in 0 until heard.size - w step w) {
                var re = 0.0; var im = 0.0; var e = 0.0
                for (i in 0 until w) { val x = heard[s + i].toDouble(); re += x * sin(2 * PI * 440 * i / AUDIO_RATE); im += x * kotlin.math.cos(2 * PI * 440 * i / AUDIO_RATE); e += x * x }
                tone += 2 * (re * re + im * im) / w / (e + 1); windows++
            }
            tone /= windows
            println("audio loss $loss jitter ${jitterMs}ms: rms ${rms.toInt()}, tone share ${"%.3f".format(tone)}, target ${receiver.jitter.targetMs.toInt()} ms, held ${receiver.jitter.bufferedMs} ms, underruns ${receiver.jitter.underruns}")
            assertTrue(rms in 7_500.0..9_000.0)
            assertTrue(tone > 0.95)
            assertTrue(receiver.jitter.targetMs in 20.0..120.0)
        }
    }

    @Test fun soundThatWasSwitchedOffComesBackWithoutDelay() {
        val b = JitterBuffer()
        val data = ByteArray(20); val out = ByteArray(1500)
        for (i in 0 until 200) { b.put(i, data, 0, 20, i * 10_000L); b.take(out) }
        // A minute later the numbers go on where they stopped.
        for (i in 200 until 500) { b.put(i, data, 0, 20, 60_000_000L + i * 10_000L); b.take(out) }
        assertTrue("target ${b.targetMs}", b.targetMs < 40)
        assertTrue("held ${b.bufferedMs}", b.bufferedMs < 60)
    }
}
