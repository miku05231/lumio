package app.lumio.interop

import app.lumio.core.*
import java.io.File
import java.nio.file.Files
import java.util.Random
import java.util.concurrent.CopyOnWriteArrayList
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Two whole nodes on real sockets. */
class LoopbackTest {
    private val folders = ArrayList<File>()
    private val nodes = ArrayList<LumioNode>()
    private fun folder() = Files.createTempDirectory("lumio-loop").toFile().also { folders += it }

    private fun node(name: String, source: HostSource?, dir: File = folder(), port: Int = 0, clipboard: Boolean = true): LumioNode = LumioNode(
        dir,
        object : NodeConfig {
            override val deviceName = name
            override val kind = DeviceKind.PHONE
            override val os = "test"
            override val allowClipboard = clipboard
        },
        source, FolderStore(File(dir, "received")), controlPort = port, mediaPort = 0, discoveryPort = 0,
    ).also { nodes += it }

    @After fun clean() {
        ViewerMedia.inboundFilter = null
        nodes.forEach { it.stop() }
        Thread.sleep(200)
        folders.forEach { it.deleteRecursively() }
    }

    private fun until(what: String, seconds: Int = 10, condition: () -> Boolean) {
        val end = System.nanoTime() + seconds * 1_000_000_000L
        while (!condition()) {
            if (System.nanoTime() > end) throw AssertionError("not reached: $what")
            Thread.sleep(10)
        }
    }

    private class Hooks : ViewerHooks {
        val clips = CopyOnWriteArrayList<String>()
        val images = CopyOnWriteArrayList<ByteArray>()
        override fun onClipboardText(text: String) { clips += text }
        override fun onClipboardImage(png: ByteArray) { images += png }
    }

    private class Watch(val session: ViewerSession, val video: CheckingSink, val audio: CheckingAudio, val hooks: Hooks) {
        val state get() = session.state.value
    }

    private fun watch(viewer: LumioNode, host: LumioNode, request: StreamRequest = StreamRequest(codecs = listOf(VideoCodec.HEVC, VideoCodec.H264))): Watch {
        val v = CheckingSink()
        val a = CheckingAudio()
        val h = Hooks()
        return Watch(viewer.connect("127.0.0.1:${host.port}", request, v, a, h)!!, v, a, h)
    }

    private fun pair(w: Watch, host: LumioNode) {
        until("pairing code") { host.pairing.value != null && w.state.pairingCode != null }
        assertEquals(host.pairing.value!!.code, w.state.pairingCode)
        assertTrue(Regex("\\d{6}").matches(w.state.pairingCode!!))
        host.pairing.value!!.answer(true)
    }

    @Test fun wholeSession() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val viewer = node("平板", null)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 120 }
        assertEquals(SessionPhase.STREAMING, w.state.phase)
        assertEquals("手机", w.state.deviceName)
        assertEquals(listOf("平板"), host.host.value.viewers)

        exerciseAll(w.session)
        until("input") { "system 2" in source.events && "你好" in source.texts && source.clipboard == "剪贴板" && source.image != null }
        assertEquals(
            listOf("button 1 true 32767 32767", "button 1 false -1 -1", "wheel -120 0", "key 17 0 true", "key 65 0 true", "key 65 0 false", "key 17 0 false", "touch 3 DOWN 65535 0", "system 2"),
            source.events.filter { !it.startsWith("move") && !it.startsWith("pad") && !it.startsWith("relative") },
        )
        assertTrue("pad 0 4096 -32768" in source.events)
        assertArrayEquals(tinyPng, source.image)
        host.shareClipboard("从手机来")
        host.shareClipboardImage(tinyPng)
        until("clipboard back") { w.hooks.clips.contains("从手机来") && w.hooks.images.size == 1 }

        // View only: nothing goes out any more.
        w.session.setViewOnly(true)
        until("release") { source.events.last() == "release" }
        Thread.sleep(200)
        val before = source.events.size
        w.session.key(1, 0, true)
        w.session.sendText("nein")
        Thread.sleep(200)
        assertEquals(before, source.events.size)
        w.session.setViewOnly(false)

        source.rotate()
        until("config") { w.state.format?.width == 1080 && w.video.formats.last().height == 1920 }
        val f = w.video.frames
        until("frames after the change") { w.video.frames > f + 60 }

        w.session.setBitrate(3000)
        until("bitrate") { source.bitrateKbps in 2000..3000 }
        until("statistics") { w.state.stats.rttMs > 0 && w.state.stats.fps > 40 && host.host.value.fps > 40 }
        until("sound") { w.audio.rms > 4000 }
        assertEquals(emptyList<String>(), w.video.errors)
        println("loopback: ${w.video.frames} frames, ${w.video.keyFrames} key, stats ${w.state.stats}, rms ${w.audio.rms.toInt()}")
        w.session.close()
        until("host is idle") { host.host.value.phase == HostPhase.LISTENING }
        until("viewer ended") { w.state.phase == SessionPhase.ENDED }
        assertNull(w.state.endReason)
        assertEquals("release", source.events.last())

        // The second time no pairing is needed.
        val again = watch(viewer, host)
        until("second session") { again.video.frames > 30 }
        assertNull(again.state.pairingCode)
        host.setHosting(false)
        until("ended by host") { again.state.phase == SessionPhase.ENDED }
        assertEquals("对方停止了投屏", again.state.endReason)
        val refused = watch(viewer, host)
        until("waiting") { refused.state.waiting != null }
        host.declineCast()
        until("not hosting") { refused.state.phase == SessionPhase.ENDED }
        assertEquals("对方没有同意投屏", refused.state.endReason)
        assertTrue(refused.hooks.clips.isEmpty())
    }

    @Test fun aForgottenDeviceLosesPictureAndControlAtOnce() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val viewer = node("平板", null)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 30 }
        w.session.key(65, 0, true)
        until("key") { source.events.lastOrNull() == "key 65 0 true" }
        host.forget("0".repeat(64))
        Thread.sleep(200)
        assertEquals("somebody else was forgotten", SessionPhase.STREAMING, w.state.phase)

        host.forget(viewer.identity.fingerprint)
        until("released", 2) { source.events.last() == "release" }
        until("ended", 2) { w.state.phase == SessionPhase.ENDED }
        assertEquals("对方取消了配对", w.state.endReason)
        until("host is idle") { host.host.value.phase == HostPhase.LISTENING }
        assertFalse(host.devices.value.any { it.trusted })

        source.onStopped = { host.setHosting(false) }
        // It is a stranger again: the digits first, and then the owner is asked about the screen too.
        val again = watch(viewer, host)
        pair(again, host)
        until("asked") { again.state.waiting != null }
        assertEquals(0, again.video.frames)
        host.setHosting(true)
        until("streaming again") { again.video.frames > 30 }
        again.session.close()
    }

    @Test fun aForgottenDeviceCannotGoOnSendingFiles() {
        val host = node("手机", FakeSource()).apply { start(); setHosting(true) }
        val viewer = node("平板", null)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 10 }
        w.session.close()
        until("viewer ended") { w.state.phase == SessionPhase.ENDED }
        val slow = object : OutgoingFile {
            override val name = "long.bin"
            override val size = 400_000_000L
            override fun open() = object : java.io.InputStream() {
                override fun read() = 7
                override fun read(b: ByteArray, off: Int, len: Int): Int { Thread.sleep(2); return len }
            }
        }
        val keys = viewer.sendFiles(viewer.devices.value.single(), listOf(slow))
        until("on its way") { (host.transfers.value.singleOrNull()?.done ?: 0) > 1_000_000 }
        host.forget(viewer.identity.fingerprint)
        until("broken off", 3) { viewer.transfers.value.first { it.key == keys[0] }.error != null && host.transfers.value.single().error != null }
        val got = host.transfers.value.single().done
        Thread.sleep(300)
        assertEquals(got, host.transfers.value.single().done)
    }

    @Test fun aRequestWaitsUntilTheOwnerStartsCasting() {
        val host = node("手机", FakeSource()).apply { start() }
        val viewer = node("平板", null)
        val wanted = CopyOnWriteArrayList<String>()
        var settled = 0
        host.onCastWanted = { wanted += it }
        host.onCastSettled = { settled++ }
        val w = watch(viewer, host)
        pair(w, host)
        until("asked") { wanted.isNotEmpty() && w.state.waiting != null }
        assertEquals(listOf("平板"), wanted)
        assertTrue(w.state.waiting!!.contains("手机"))
        host.setHosting(true)
        until("streaming") { w.video.frames > 10 }
        assertNull(w.state.waiting)
        assertEquals(1, settled)

        // A viewer that gives up takes its question with it.
        w.session.close()
        host.setHosting(false)
        until("ended") { w.state.phase == SessionPhase.ENDED }
        val again = watch(viewer, host)
        until("asked again") { wanted.size == 2 }
        again.session.close()
        until("settled") { settled == 2 }
    }

    @Test fun whoComesRightBackIsNotAskedAboutAgain() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val wanted = CopyOnWriteArrayList<String>()
        host.onCastWanted = { wanted += it }
        source.onStopped = { host.setHosting(false) }
        val viewer = node("平板", null)
        val other = node("电脑", null)
        // The other device is paired already, so that only the question about the screen is left.
        val before = watch(other, host).also { pair(it, host) }
        until("paired") { before.video.frames > 5 }
        before.session.close()
        until("rests") { source.rests.size == 1 }
        host.setHosting(false)
        host.setHosting(true)

        val first = watch(viewer, host).also { pair(it, host) }
        until("streaming") { first.video.frames > 10 }
        first.session.close()
        until("rests again") { source.rests.size == 2 }
        assertEquals("said goodbye", 10_000L, source.rests[1])

        // The same device again, as after a change of the resolution.
        val again = watch(viewer, host)
        until("streaming again") { again.video.frames > 10 }
        assertEquals(emptyList<String>(), wanted)
        val c = ViewerSession::class.java.getDeclaredField("connection").apply { isAccessible = true }.get(again.session) as ControlConnection
        val seen = again.video.frames
        c.close("cable pulled")
        until("rests after a loss") { source.rests.size == 3 }
        assertEquals("connection lost", 30_000L, source.rests[2])
        until("reconnected") { again.state.phase == SessionPhase.STREAMING && again.video.frames > seen + 10 }
        assertEquals(emptyList<String>(), wanted)
        again.session.close()
        until("rests at the end") { source.rests.size == 4 }

        // Somebody else needs an answer of the owner.
        val stranger = watch(other, host)
        until("asked") { wanted == listOf("电脑") && stranger.state.waiting != null }
        assertEquals(0, stranger.video.frames)
        host.setHosting(true)
        until("let in") { stranger.video.frames > 10 }
        stranger.session.close()
    }

    @Test fun aRestThatIsOverNeedsANewAnswer() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val wanted = CopyOnWriteArrayList<String>()
        host.onCastWanted = { wanted += it }
        source.onStopped = { host.setHosting(false) }
        val viewer = node("平板", null)
        val first = watch(viewer, host).also { pair(it, host) }
        until("streaming") { first.video.frames > 10 }
        first.session.close()
        until("rests") { source.rests.size == 1 }
        source.expired = true // the phone slept, its timer did not run
        val late = watch(viewer, host)
        until("asked") { wanted == listOf("平板") && late.state.waiting != null }
        assertEquals(0, late.video.frames)
        late.session.close()
    }

    @Test fun aViewerIsNotRefusedBecauseOfItsOwnDeadConnection() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val wanted = CopyOnWriteArrayList<String>()
        host.onCastWanted = { wanted += it }
        val viewer = node("平板", null)
        val old = watch(viewer, host).also { pair(it, host) }
        until("streaming") { old.video.frames > 10 }
        // The host has not noticed yet that the first one is gone, and the new one asks for another codec.
        val back = watch(viewer, host, StreamRequest(codecs = listOf(VideoCodec.H264)))
        until("streaming again") { back.video.frames > 10 }
        assertEquals(VideoCodec.H264, back.state.format!!.codec)
        until("the old one has ended for good") { old.state.phase == SessionPhase.ENDED }
        assertEquals(listOf("平板"), host.host.value.viewers)
        assertEquals("平板", host.host.value.controller)
        assertEquals(emptyList<String>(), wanted)
        val n = back.video.frames
        until("and it goes on") { back.video.frames > n + 60 }
        back.session.close()
    }

    @Test fun theQuestionStaysWhileSomebodyElseStillWaits() {
        val host = node("手机", FakeSource()).apply { start() }
        val next = CopyOnWriteArrayList<String>()
        host.onCastSettled = { next += it ?: "nobody" }
        val a = watch(node("平板", null), host)
        pair(a, host)
        until("first waits") { a.state.waiting != null }
        val b = watch(node("电脑", null), host)
        pair(b, host)
        until("second waits") { b.state.waiting != null }
        b.session.close()
        until("second left") { next.size == 1 }
        assertEquals("平板", next[0])
        host.declineCast()
        until("first refused") { a.state.phase == SessionPhase.ENDED }
        until("nobody waits") { next.size == 2 }
        assertEquals("nobody", next[1])
    }

    @Test fun soundCanBeTurnedOnInASessionThatBeganSilent() {
        val host = node("手机", FakeSource()).apply { start(); setHosting(true) }
        val viewer = node("平板", null)
        val w = watch(viewer, host, StreamRequest(codecs = listOf(VideoCodec.H264), audio = false))
        pair(w, host)
        until("streaming") { w.video.frames > 30 }
        assertTrue(w.audio.rms < 100)
        w.session.setAudio(true)
        until("sound") { w.audio.rms > 4000 }
    }

    @Test fun aClosedClipboardStaysClosedInBothDirections() {
        val source = FakeSource()
        val host = node("手机", source).apply { start(); setHosting(true) }
        val viewer = node("平板", null, clipboard = false)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 10 }
        w.session.sendClipboardText("bleibt hier")
        host.shareClipboard("kommt nicht an")
        host.shareClipboardImage(tinyPng)
        Thread.sleep(500)
        assertNull(source.clipboard)
        assertTrue(w.hooks.clips.isEmpty() && w.hooks.images.isEmpty())
    }

    private fun exerciseAll(s: ViewerSession) {
        s.pointerAbsolute(0.1, 0.2)
        s.button(1, true, 0.5, 0.5); s.button(1, false); s.wheel(-120, 0); s.chord(0x11, 0x41)
        s.touch(3, TouchPhase.DOWN, 1.0, 0.0, 0.5); s.gamepad(0, PadState(PadButton.A, lx = -32768)); s.system(2)
        s.sendText("你好"); s.sendClipboardText("剪贴板"); s.sendClipboardImage(tinyPng)
    }

    @Test fun refusalAndBlocking() {
        val host = node("主机", FakeSource()).apply { start(); setHosting(true) }
        val viewer = node("访客", null)
        repeat(3) {
            val w = watch(viewer, host)
            until("request") { host.pairing.value != null }
            host.pairing.value!!.answer(false)
            until("ended") { w.state.phase == SessionPhase.ENDED }
            assertEquals("对方拒绝了配对", w.state.endReason)
            until("gate is free") { host.pairing.value == null }
        }
        val w = watch(viewer, host)
        until("ignored", 15) { w.state.phase == SessionPhase.ENDED }
        assertNull(host.pairing.value)
        assertFalse(viewer.trust.isTrusted(host.identity.fingerprint))
    }

    @Test fun changedIdentityIsRefused() {
        val host = node("主机", FakeSource()).apply { start(); setHosting(true) }
        val viewer = node("访客", null)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 5 }
        w.session.close()
        val device = viewer.devices.value.single()
        val other = node("冒充者", FakeSource()).apply { start(); setHosting(true) }
        val s = viewer.connect(device.copy(port = other.port), StreamRequest(), CheckingSink(), null, Hooks())
        until("refused") { s.state.value.phase == SessionPhase.ENDED }
        assertTrue(s.state.value.endReason!!.contains("身份"))
    }

    @Test fun lossyNetworkKeepsReferencesWhole() {
        val r = Random(9)
        ViewerMedia.inboundFilter = { _, _ -> synchronized(r) { r.nextDouble() >= 0.05 } }
        val source = FakeSource()
        val host = node("主机", source).apply { start(); setHosting(true) }
        val w = watch(node("访客", null), host)
        pair(w, host)
        until("frames", 20) { w.video.frames > 600 }
        println("5 % loss over sockets: ${w.video.frames} frames, ${w.video.keyFrames} key frames, ${w.state.stats}")
        assertEquals(emptyList<String>(), w.video.errors)
        assertTrue(w.state.stats.recovered > 0)
        w.session.close()
    }

    @Test fun reconnectsAfterTheHostVanished() {
        val dir = folder()
        val first = node("主机", FakeSource(), dir).apply { start(); setHosting(true) }
        val port = first.port
        val w = watch(node("访客", null), first)
        pair(w, first)
        until("streaming") { w.video.frames > 30 }
        w.session.setMuteHost(true)
        // The process dies: sockets close without a word of goodbye.
        val server = LumioNode::class.java.getDeclaredField("server").apply { isAccessible = true }.get(first) as java.net.ServerSocket
        server.close()
        val c = ViewerSession::class.java.getDeclaredField("connection").apply { isAccessible = true }.get(w.session) as ControlConnection
        c.close("cable pulled")
        until("reconnecting") { w.state.phase == SessionPhase.RECONNECTING }
        until("old session is gone") { first.host.value.viewers.isEmpty() }
        val again = FakeSource()
        val second = node("主机", again, dir, port).apply { start(); setHosting(true) }
        val seen = w.video.frames
        until("streaming again", 15) { w.state.phase == SessionPhase.STREAMING && w.video.frames > seen + 30 }
        assertEquals(emptyList<String>(), w.video.errors)
        assertEquals(listOf("访客"), second.host.value.viewers)
        until("the host is muted again") { again.speakerMuted }
        w.session.close()
    }

    @Test fun twoViewersShareOneEncoder() {
        val source = FakeSource()
        val host = node("主机", source).apply { start(); setHosting(true) }
        val a = watch(node("甲", null), host).also { pair(it, host) }
        until("first") { a.video.frames > 30 }
        val b = watch(node("乙", null), host, StreamRequest(codecs = listOf(VideoCodec.HEVC, VideoCodec.H264), role = ViewerRole.WATCH))
            .also { until("gate") { host.pairing.value != null }; pair(it, host) }
        until("both") { b.video.frames > 60 }
        assertTrue(a.state.caps.input)
        assertFalse("the second one only watches", b.state.caps.input)
        assertTrue(a.state.controlling && !a.state.watching)
        assertTrue(b.state.watching && !b.state.controlling)
        assertEquals(2, a.state.viewerCount)
        assertEquals(2, b.state.viewerCount)
        assertEquals("甲", host.host.value.controller)
        assertEquals(listOf("乙"), host.host.value.watching)
        a.session.close()
        until("one left") { host.host.value.viewers == listOf("乙") }
        until("viewer count follows") { b.state.viewerCount == 1 }
        assertTrue("a watcher stays a watcher after the controller leaves", b.state.watching && !b.state.controlling)
        val n = b.video.frames
        until("the other goes on") { b.video.frames > n + 60 }
        assertEquals(emptyList<String>(), a.video.errors + b.video.errors)
        b.session.close()
    }

    @Test fun threeWatchersWithOneOnALossyLink() {
        val r = Random(31)
        val source = FakeSource()
        val host = node("主机", source).apply { start(); setHosting(true) }
        val controller = watch(node("控制者", null), host).also { pair(it, host) }
        until("controller frames") { controller.video.frames > 30 }
        val request = StreamRequest(codecs = listOf(VideoCodec.HEVC, VideoCodec.H264), role = ViewerRole.WATCH)
        fun watcher(name: String) = watch(node(name, null), host, request).also {
            until("gate for $name") { host.pairing.value != null }
            pair(it, host)
        }
        val clear = watcher("清楚")
        val lossy = watcher("雨里")
        val clear2 = watcher("清楚二")
        until("all four screens") { listOf(clear, lossy, clear2).all { it.video.frames > 80 } }
        assertEquals(4, host.host.value.viewers.size)
        assertEquals("控制者", host.host.value.controller)
        assertEquals(setOf("清楚", "雨里", "清楚二"), host.host.value.watching.toSet())
        assertEquals(4, controller.state.viewerCount)
        assertFalse(clear.state.caps.input || lossy.state.caps.input || clear2.state.caps.input)

        val media = ViewerSession::class.java.getDeclaredField("media").apply { isAccessible = true }.get(lossy.session)
        val opener = media.javaClass.getDeclaredField("opener").apply { isAccessible = true }.get(media)
        val losingStream = opener.javaClass.getDeclaredField("streamId").apply { isAccessible = true }.getInt(opener)
        ViewerMedia.inboundFilter = { datagram, length ->
            if (length < 4) true
            else {
                val stream = ((datagram[2].toInt() and 255) shl 8) or (datagram[3].toInt() and 255)
                stream != losingStream || synchronized(r) { r.nextDouble() >= 0.20 }
            }
        }
        val startFrames = listOf(clear, lossy, clear2).map { it.video.frames }
        val startEvents = controller.video.errors.size
        until("healthy viewers keep moving", 20) {
            clear.video.frames > startFrames[0] + 240 && clear2.video.frames > startFrames[2] + 240
        }
        until("loss is visible", 20) { lossy.state.stats.lossPercent > 0.0 }
        assertTrue("lossy watcher still has a picture: ${lossy.video.frames}", lossy.video.frames > startFrames[1] + 20)
        assertTrue("only the lossy sender loses pictures", clear.video.errors.isEmpty() && clear2.video.errors.isEmpty())
        assertTrue("controller mainly sets the encoder rate", controller.state.controlling)
        assertEquals(startEvents, controller.video.errors.size)
        controller.session.setBitrate(4200)
        until("controller rate applies") { source.bitrateKbps in 3000..4200 }
        assertTrue(lossy.video.frames < clear.video.frames || lossy.state.stats.lossPercent > 5.0)
        controller.session.close()
        until("three viewers stay", 10) { host.host.value.viewers.size == 3 && host.host.value.controller == null }
        val beforeSecondLeave = clear.video.frames
        clear.session.close()
        until("remaining pictures continue", 10) { clear2.video.frames > beforeSecondLeave + 30 }
        lossy.session.close(); clear2.session.close()
        until("host shuts down with the last viewer", 10) { host.host.value.phase == HostPhase.LISTENING }
    }

    @Test fun secondControllerIsOfferedWatchRole() {
        val source = FakeSource()
        val host = node("主机", source).apply { start(); setHosting(true) }
        val first = watch(node("甲", null), host).also { pair(it, host) }
        until("first frames") { first.video.frames > 10 }
        val second = watch(node("乙", null), host)
        until("second pairing gate") { host.pairing.value != null }
        host.pairing.value!!.answer(true)
        until("second refused as controller") { second.state.phase == SessionPhase.ENDED }
        assertTrue(second.state.endReason.orEmpty().contains("只想观看"))
        val watching = watch(node("乙", null), host, StreamRequest(codecs = listOf(VideoCodec.HEVC, VideoCodec.H264), role = ViewerRole.WATCH))
            .also { until("pair gate") { host.pairing.value != null }; pair(it, host) }
        until("watcher picture") { watching.video.frames > 10 }
        assertTrue(watching.state.watching)
        assertTrue("watcher has no input", !watching.state.caps.input)
        first.session.close(); watching.session.close()
    }

    @Test fun viewOnlyMuteAndLockOnEnd() {
        val source = FakeSource()
        val host = node("主机", source).apply { start(); setHosting(true) }
        val w = watch(node("访客", null), host).also { pair(it, host) }
        until("frames") { w.video.frames > 10 }
        w.session.pointerRelative(5, 6)
        until("held release baseline") { "relative 5 6" in source.events }
        w.session.setViewOnly(true)
        until("view only releases held input") { source.events.last() == "release" }
        Thread.sleep(150)
        val count = source.events.size
        val texts = source.texts.size
        w.session.key(65, 0, true); w.session.pointerRelative(1, 1); w.session.sendText("不许")
        w.session.sendClipboardText("禁止")
        Thread.sleep(250)
        assertEquals(count, source.events.size)
        assertEquals(texts, source.texts.size)
        assertNull(source.clipboard)
        w.session.setViewOnly(false)
        until("control returns after view only") {
            // The unlock travels over TCP while key events use UDP; resend until the host has applied it.
            w.session.key(66, 0, true)
            "key 66 0 true" in source.events
        }

        w.session.setMuteHost(true)
        until("host speakers muted") { source.speakerMuted }
        val audioBefore = w.audio.rms
        until("sound still reaches the viewer") { w.audio.rms > 3000.0 }
        w.session.setLockOnEnd(true)
        w.session.close()
        until("lock on end") { "power lock" in source.events }
        until("host unmuted and idle") { !source.speakerMuted && host.host.value.phase == HostPhase.LISTENING }
        assertTrue(audioBefore >= 0.0)
    }

    @Test fun filesArriveWholeAndResume() {
        val hostDir = folder()
        val host = node("主机", FakeSource(), hostDir).apply { start(); setHosting(true) }
        val viewer = node("访客", null)
        val w = watch(viewer, host)
        pair(w, host)
        until("streaming") { w.video.frames > 5 }
        w.session.close()
        val source = folder()
        val r = Random(4)
        val big = File(source, "影片 1.bin").apply { writeBytes(ByteArray(30_000_000).also(r::nextBytes)) }
        val empty = File(source, "空.txt").apply { createNewFile() }
        val device = viewer.devices.value.single()

        // Break the connection in the middle.
        var keys = viewer.sendFiles(device, listOf(object : OutgoingFile {
            override val name = big.name
            override val size = big.length()
            override fun open() = object : java.io.FilterInputStream(big.inputStream()) {
                var n = 0L
                override fun read(b: ByteArray, off: Int, len: Int): Int { if (n > 12_000_000) throw java.io.IOException("cut"); return super.read(b, off, len).also { n += it } }
            }
        }))
        until("cut") { viewer.transfers.value.first { it.key == keys[0] }.error != null }
        val received = File(hostDir, "received")
        until("part stays") { received.listFiles()?.any { it.name.endsWith(".part") && it.length() > 1_000_000 } == true && host.transfers.value.single().error != null }
        val kept = received.listFiles()!!.single().length()

        keys = viewer.sendFiles(device, listOf(DiskFile(big), DiskFile(empty)))
        until("sent", 20) { viewer.transfers.value.count { it.finished } == 2 }
        assertArrayEquals(big.readBytes(), File(received, big.name).readBytes())
        assertEquals(0, File(received, empty.name).length())
        assertTrue(received.listFiles()!!.none { it.name.endsWith(".part") })
        println("file resumed after $kept bytes")
        // Never overwritten.
        viewer.sendFiles(device, listOf(DiskFile(big)))
        until("again") { File(received, "影片 1 (2).bin").exists() }
        assertNotNull(keys)
    }

    @Test fun untrustedPeersGetNothing() {
        val host = node("主机", FakeSource()).apply { start(); setHosting(true) }
        val me = Identity.create()
        val c = ControlConnection(Tls(me).connect(java.net.InetAddress.getLoopbackAddress(), host.port), "x")
        val got = CopyOnWriteArrayList<JsonObject>()
        c.start(object : ControlConnection.Listener {
            override fun onMessage(message: JsonObject) { got += message }
            override fun onClosed(reason: String) {}
        })
        c.send("hello", "v" to 1, "id" to me.deviceId, "name" to "x", "kind" to "pc", "purpose" to "session")
        until("welcome") { got.isNotEmpty() }
        assertEquals(false, got[0].bool("trusted"))
        assertEquals(emptyList<Any>(), got[0].list("displays"))
        c.send("start", "codecs" to listOf("h264"))
        c.send("offer", "transferId" to 1, "name" to "x", "size" to 5)
        c.send("clip", "text" to "x")
        // A revealed nonce that does not match the commitment closes the connection.
        Thread.sleep(300)
        assertEquals(1, got.size)
        c.send("pair", "commit" to Pairing.encode(ByteArray(32)))
        until("nonce") { got.any { it.str("t") == "pairNonce" } }
        c.send("pairReveal", "nonce" to Pairing.encode(ByteArray(32) { 1 }))
        Thread.sleep(300)
        assertNull(host.pairing.value)
        assertFalse(host.trust.isTrusted(me.fingerprint))
        c.close("done")
    }
}
