package app.lumio.core

import java.io.IOException
import java.net.InetSocketAddress
import java.net.SocketAddress
import java.net.StandardSocketOptions
import java.nio.ByteBuffer
import java.nio.channels.ClosedChannelException
import java.nio.channels.DatagramChannel
import java.security.SecureRandom
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/** Refuses a session with a text that the viewer shows as it is. */
class HostRefused(val code: String, message: String) : Exception(message)

/** Encoded media of the one running capture. Calls come from the encoder threads. */
interface HostOutput {
    /** [captureUs] is on the [nowUs] clock. */
    fun onVideo(data: ByteArray, size: Int, keyFrame: Boolean, captureUs: Long)
    fun onAudio(opus: ByteArray, size: Int, captureUs: Long)
    fun onFormat(format: VideoFormat)
    fun onFault(message: String)
}

/** The device's own screen. Implemented with MediaProjection in the app and with fake media in tests. */
interface HostSource {
    /** What the host offers right now. Asked again for every session. */
    fun caps(): RemoteCaps
    fun displays(): List<DisplayInfo>
    /** Starts capture and encoding for the first viewer, or throws [HostRefused]. */
    fun start(request: StreamRequest, viewerName: String, output: HostOutput): VideoFormat
    fun stop()
    /**
     * The last viewer is gone but may be back within [ms] milliseconds: after a change of codec or size, or when its network
     * failed. The permission of the owner is kept for that long, nothing is captured meanwhile. [start] ends the rest,
     * otherwise it becomes a [stop].
     */
    fun rest(ms: Long) = stop()
    /** The time of [rest] is over. Timers stand still while a phone sleeps, so this is asked before anybody is let in again. */
    fun restExpired(): Boolean = false
    fun requestKeyFrame()
    fun setBitrate(kbps: Int)
    fun setFps(fps: Int)
    fun selectDisplay(id: String) {}
    val sendsAudio: Boolean
    /** Silences the local speakers without interrupting the captured stream. Must be safe to call repeatedly. */
    fun setSpeakerMuted(on: Boolean) {}
    /** Null: this device cannot be controlled at the moment. */
    val input: InputTarget?
    fun typeText(text: String)
    fun power(action: String)
    fun privacy(on: Boolean) {}
    fun setClipboardText(text: String)
    fun setClipboardImage(png: ByteArray)
}

enum class HostPhase { OFF, LISTENING, ACTIVE }

data class HostStatus(
    val phase: HostPhase = HostPhase.OFF, val viewers: List<String> = emptyList(), val format: VideoFormat? = null,
    val fps: Double = 0.0, val sentMbps: Double = 0.0, val lossPercent: Double = 0.0, val rttMs: Double = 0.0,
    val controller: String? = null, val watching: List<String> = emptyList(),
)

/** All viewers of this device: they share one encoder and one UDP socket, each with its own keys and counters. */
internal class HostHub(private val node: LumioNode, private val source: HostSource) : HostOutput {
    private val peers = CopyOnWriteArrayList<HostPeer>()
    private val lock = Any()
    private var channel: DatagramChannel? = null
    private var format: VideoFormat? = null
    private var running = false
    private var lastKeyRequestUs = 0L
    private var speakerMuted = false
    private val random = SecureRandom()

    /** The device the owner agreed to. While nobody watches, only this one may come back without a new question. */
    private var lastViewer: String? = null
    val resting: Boolean get() = synchronized(lock) { !running && lastViewer != null }

    /** False: the owner agreed to show the screen to another device, not to this one. */
    fun admits(fingerprint: String): Boolean = synchronized(lock) {
        running || lastViewer == null || (lastViewer == fingerprint && !source.restExpired())
    }
    /** Casting began or ended: everything before is over. */
    fun forgetViewer() = synchronized(lock) { lastViewer = null }

    val busy: Boolean get() = peers.isNotEmpty()
    val allowClipboard: Boolean get() = node.config.allowClipboard

    fun isController(peer: HostPeer): Boolean = peer.controlling

    /** Opens a session for one connection. Runs on that connection's thread and returns when it is over. */
    fun serve(connection: ControlConnection, inbox: LinkedBlockingQueue<JsonObject>, viewerName: String, start: JsonObject, closedType: String, onImage: (Long, Long) -> Unit) {
        val request = StreamRequest(
            if (start.str("mode") == "extend") StreamMode.EXTEND else StreamMode.MIRROR,
            start.str("displayId"),
            edge(start.int("width")), edge(start.int("height")),
            (start.int("fps") ?: 60).coerceIn(10, 240), (start.int("bitrateKbps") ?: 0).coerceIn(0, 500_000),
            start.list("codecs").mapNotNull { VideoCodec.of(it as? String) }.ifEmpty { listOf(VideoCodec.H264) },
            start.bool("audio") ?: true, (start.int("maxDatagram") ?: DEFAULT_MAX_DATAGRAM).coerceIn(576, 1472),
        )
        val role = if (start.str("role") == ViewerRole.WATCH.wire) ViewerRole.WATCH else ViewerRole.CONTROL
        val peer: HostPeer
        synchronized(lock) {
            // A viewer whose network changed is back before its old connection is known to be dead.
            for (old in peers.filter { it.connection.peerFingerprintHex == connection.peerFingerprintHex }) {
                old.replaced = true
                peers.remove(old)
                old.end("这台设备重新建立了连接")
                old.close()
            }
            // What it wants now may be another size or codec than before.
            if (running && peers.isEmpty()) {
                running = false
                source.rest(REST_LOST_MS)
                unmute()
            }
            if (peers.size >= MAX_VIEWERS) throw HostRefused("busy", "观看这台设备的人已经满了")
            val currentController = peers.firstOrNull { it.controlling }
            val asController = when (role) {
                ViewerRole.WATCH -> {
                    if (!running || peers.isEmpty()) throw HostRefused("idle", "对方现在没有在共享画面")
                    false
                }
                ViewerRole.CONTROL -> {
                    if (currentController != null) {
                        throw HostRefused("busy", "对方正在被“${currentController.name}”使用，稍后再试；只想观看时，请以观看方式加入")
                    }
                    true
                }
            }
            val wasRunning = running
            val f = if (wasRunning) {
                val current = format!!
                if (current.codec !in request.codecs) throw HostRefused("codec", "正在使用 ${current.codec.label} 投屏，这台设备无法解码")
                current
            } else {
                source.start(request, viewerName, this).also { format = it; running = true }
            }
            val udp = channel ?: openChannel().also { channel = it }
            var id: Int
            do { id = random.nextInt() } while (peers.any { it.streamId == id and 0xFFFF })
            peer = HostPeer(this, connection, source, viewerName, request, id, f, udp, random, asController)
            peers.add(peer)
            if (asController) lastViewer = connection.peerFingerprintHex
            // A new controller takes over the encoder after an earlier controller left the watchers.
            if (wasRunning && asController) {
                applyRate()
                applyFps()
            }
        }
        Log.i(TAG, "$viewerName watches, ${format?.codec?.label} ${format?.width}x${format?.height}")
        var left = false
        try {
            val f = format!!
            connection.send(
                mapOf(
                    "t" to "started", "sessionId" to (peer.sessionId.toLong() and 0xFFFFFFFFL), "udpPort" to (channel!!.localAddress as InetSocketAddress).port,
                    "key" to Pairing.encode(peer.key), "salt" to Pairing.encode(peer.salt), "fecPercent" to 10,
                    "caps" to capsFor(peer).toJson(),
                    "audio" to if (source.sendsAudio) mapOf("rate" to AUDIO_RATE, "channels" to AUDIO_CHANNELS, "frameMs" to 10) else null,
                ) + describe(f, peer),
            )
            notifyViewers()
            node.updateHost()
            left = peer.run(inbox, closedType, onImage)
        } finally {
            peer.close()
            var lockOnEnd = false
            synchronized(lock) {
                peers.remove(peer)
                lockOnEnd = !peer.replaced && peer.lockOnEnd && source.caps().power
                if (peers.isEmpty()) shutdown(if (left) REST_LEFT_MS else REST_LOST_MS) else {
                    applyRate()
                    applyMute()
                    notifyViewers()
                }
            }
            if (lockOnEnd) source.power("lock")
            Log.i(TAG, "$viewerName left")
            node.updateHost()
        }
    }

    /** 0 stands for the size of the screen itself. */
    private fun edge(v: Int?): Int = if (v == null || v <= 0) 0 else v.coerceIn(160, 7680)

    private fun capsFor(peer: HostPeer): RemoteCaps {
        val base = source.caps()
        return base.copy(
            input = source.input != null && isController(peer), watch = true, viewOnly = true,
            muteHost = true, lockOnEnd = base.power,
        )
    }

    private fun notifyViewers() {
        val list = peers.toList()
        for (p in list) {
            p.connection.send(mapOf("t" to "viewers", "count" to list.size, "controlling" to p.controlling))
        }
    }

    /** Local sound is muted while at least one controlling viewer asked for it. */
    fun applyMute() {
        val want = peers.any { it.muteHost }
        if (want == speakerMuted) return
        speakerMuted = want
        source.setSpeakerMuted(want)
    }

    private fun describe(f: VideoFormat, peer: HostPeer): JsonObject = mapOf(
        "codec" to f.codec.wire, "width" to f.width, "height" to f.height, "fps" to f.fps,
        "bitrateKbps" to peer.rate.kbps, "displayId" to (peer.request.displayId ?: source.displays().firstOrNull()?.id),
    )

    private fun openChannel(): DatagramChannel {
        val c = DatagramChannel.open()
        c.setOption(StandardSocketOptions.SO_SNDBUF, 4 * 1024 * 1024)
        try {
            c.bind(InetSocketAddress(node.mediaPort))
        } catch (e: IOException) {
            Log.w(TAG, "media port ${node.mediaPort} is taken, using a free one: ${e.message}")
            c.bind(InetSocketAddress(0))
        }
        Thread({ receive(c) }, "lumio-host-rx").apply { isDaemon = true; priority = Thread.MAX_PRIORITY; start() }
        Thread({ tick(c) }, "lumio-host-tick").apply { isDaemon = true; start() }
        return c
    }

    private fun shutdown(restMs: Long) {
        if (running) {
            running = false
            if (node.hosting) source.rest(restMs) else source.stop()
        }
        channel?.close()
        channel = null
        format = null
        unmute()
    }

    private fun unmute() {
        if (!speakerMuted) return
        speakerMuted = false
        source.setSpeakerMuted(false)
    }

    fun endAll(reason: String) {
        for (p in peers) p.end(reason)
    }

    /** The owner took the trust back: picture and control end now, not when the other side has heard of it. */
    fun revoke(fingerprint: String) {
        // The screen that rests for this device rests for nobody now. Whoever comes next is asked about.
        synchronized(lock) { if (lastViewer == fingerprint) lastViewer = "" }
        for (p in peers) if (p.connection.peerFingerprintHex == fingerprint) {
            p.end("对方取消了配对")
            p.close()
        }
    }

    private fun receive(c: DatagramChannel) {
        val datagram = ByteArray(2048)
        val wrapped = ByteBuffer.wrap(datagram)
        while (c.isOpen) {
            try {
                wrapped.clear()
                val from = c.receive(wrapped) ?: continue
                val length = wrapped.position()
                if (length < Wire.OVERHEAD) continue
                val stream = datagram.u16(2)
                for (p in peers) if (p.streamId == stream) { p.onDatagram(datagram, length, from); break }
            } catch (_: ClosedChannelException) {
                return
            } catch (e: IOException) {
                Log.d(TAG, "receive: ${e.message}")
            }
        }
    }

    private fun tick(c: DatagramChannel) {
        var second = 0L
        while (c.isOpen) {
            Thread.sleep(5)
            val now = nowUs()
            for (p in peers) p.tick(now)
            if (now - second >= 1_000_000) {
                second = now
                node.updateHost()
            }
        }
    }

    // ------------------------------------------------------------ output of the encoder

    override fun onVideo(data: ByteArray, size: Int, keyFrame: Boolean, captureUs: Long) {
        for (p in peers) p.sendVideo(data, size, keyFrame, captureUs)
    }

    override fun onAudio(opus: ByteArray, size: Int, captureUs: Long) {
        for (p in peers) p.sendAudio(opus, size, captureUs)
    }

    override fun onFormat(format: VideoFormat) {
        this.format = format
        for (p in peers) {
            p.onFormat(format)
            p.connection.send(mapOf("t" to "config") + describe(format, p))
        }
        applyRate()
        node.updateHost()
    }

    override fun onFault(message: String) = endAll(message)

    /** Tells the viewers that something became possible or impossible, such as control of this device. */
    fun refreshCaps() {
        val f = format ?: return
        for (p in peers) p.connection.send(mapOf("t" to "config", "caps" to capsFor(p).toJson()) + describe(f, p))
    }

    /** Losses of several viewers become one request, not one key frame each. */
    fun requestKeyFrame() {
        val now = nowUs()
        synchronized(this) {
            if (now - lastKeyRequestUs < 100_000) return
            lastKeyRequestUs = now
        }
        source.requestKeyFrame()
    }

    /** The shared encoder follows the controlling viewer only; watchers adapt their own senders. */
    fun applyRate() {
        val controller = peers.firstOrNull { it.controlling } ?: return
        val kbps = controller.rate.encoderKbps(controller.sendsAudio)
        source.setBitrate(kbps)
    }

    fun applyFps() {
        peers.firstOrNull { it.controlling }?.let { source.setFps(it.fps) }
    }

    fun broadcastClipboard(text: String) = peers.forEach { it.connection.send("clip", "kind" to "text", "text" to text) }
    fun broadcastClipboardImage(png: ByteArray) = peers.forEach { sendImage(it.connection, png) }

    fun status(listening: Boolean): HostStatus {
        val list = peers.toList()
        if (list.isEmpty()) return HostStatus(if (listening) HostPhase.LISTENING else HostPhase.OFF)
        val controller = list.firstOrNull { it.controlling }
        val first = controller ?: list.first()
        return HostStatus(
            HostPhase.ACTIVE, list.map { it.name }, format, first.measuredFps, list.sumOf { it.measuredMbps },
            first.lossPercent, first.connection.rttUs / 1000.0, controller?.name,
            list.filter { !it.controlling }.map { it.name },
        )
    }

    private companion object {
        const val TAG = "Host"
        const val MAX_VIEWERS = 4
        /** A viewer that says goodbye may do so only to begin again with other values. */
        const val REST_LEFT_MS = 10_000L
        const val REST_LOST_MS = 30_000L
    }
}

/** One viewer of this device. */
internal class HostPeer(
    private val hub: HostHub, val connection: ControlConnection, private val source: HostSource, val name: String,
    val request: StreamRequest, val sessionId: Int, format: VideoFormat, private val channel: DatagramChannel, random: SecureRandom,
    val controlling: Boolean,
) {
    /** The same device has a newer connection. */
    @Volatile var replaced = false
    val streamId = sessionId and 0xFFFF
    val key = ByteArray(16).also(random::nextBytes)
    val salt = ByteArray(4).also(random::nextBytes)
    val rate = RateController(limit(request.bitrateKbps, format), request.bitrateKbps == 0)
    var fps = request.fps
        private set
    @Volatile var sendsAudio = request.audio && source.sendsAudio
        private set
    @Volatile var viewOnly = false
        private set
    @Volatile var muteHost = false
        private set
    @Volatile var lockOnEnd = false
        private set

    private val sender = VideoSender(key, salt, streamId, request.maxDatagram) { data, length -> transmit(data, length) }
    private val audioSealer = DatagramSealer(key, salt, Wire.AUDIO, Wire.HOST_TO_VIEWER, streamId)
    private val opener = DatagramOpener(key, salt, Wire.VIEWER_TO_HOST, streamId)
    private val plain = ByteArray(2048)
    private val audioPlain = ByteArray(1504)
    private val audioDatagram = ByteArray(1540)
    private val decoder = InputDecoder(GuardedInput())
    @Volatile private var remote: SocketAddress? = null
    @Volatile private var waitingForKey = true
    @Volatile private var closed = false
    private var format = format

    @Volatile var measuredFps = 0.0; private set
    @Volatile var measuredMbps = 0.0; private set
    @Volatile var lossPercent = 0.0; private set
    private var countedFrames = 0L
    private var countedBytes = 0L
    private var countedUs = nowUs()

    init { sender.frameIntervalUs = 1_000_000L / format.fps.coerceAtLeast(1) }

    private fun limit(kbps: Int, f: VideoFormat) =
        if (kbps > 0) kbps.coerceIn(2_000, 200_000) else automaticBitrateKbps(f.codec, f.width, f.height, f.fps)

    private fun transmit(data: ByteArray, length: Int) {
        val to = remote ?: return
        try {
            channel.send(ByteBuffer.wrap(data, 0, length), to)
        } catch (_: ClosedChannelException) {
            closed = true
        } catch (e: IOException) {
            Log.d(TAG, "send: ${e.message}")
        }
    }

    fun onDatagram(datagram: ByteArray, length: Int, from: SocketAddress) {
        if (closed) return
        val size = opener.open(datagram, length, plain)
        if (size < 0) return
        // The address is only learned from what proves to come from this viewer, and followed when it moves.
        if (from != remote) {
            val first = remote == null
            remote = from
            if (first) hub.requestKeyFrame()
        }
        val now = nowUs()
        synchronized(decoder) {
            decoder.alive(now)
            when (datagram.u8(0)) {
                Wire.INPUT -> decoder.onPayload(plain, size, datagram.u32(4), now)
                Wire.NACK -> sender.retransmit(plain, size)
            }
        }
    }

    fun tick(now: Long) {
        synchronized(decoder) { decoder.tick(now) }
        if (now - countedUs >= 1_000_000) {
            val seconds = (now - countedUs) / 1e6
            measuredFps = (sender.framesSent - countedFrames) / seconds
            measuredMbps = (sender.bytesSent - countedBytes) * 8 / 1e6 / seconds
            countedFrames = sender.framesSent
            countedBytes = sender.bytesSent
            countedUs = now
        }
        if (waitingForKey && remote != null) hub.requestKeyFrame()
    }

    fun sendVideo(data: ByteArray, size: Int, keyFrame: Boolean, captureUs: Long) {
        if (remote == null || closed) return
        if (waitingForKey) {
            if (!keyFrame) return
            waitingForKey = false
        }
        sender.send(data, 0, size, keyFrame, captureUs)
    }

    fun sendAudio(opus: ByteArray, size: Int, captureUs: Long) {
        if (remote == null || closed || !sendsAudio || size > 1500) return
        audioPlain.putU32(0, captureUs.toInt())
        System.arraycopy(opus, 0, audioPlain, 4, size)
        transmit(audioDatagram, audioSealer.seal(audioPlain, 0, 4 + size, audioDatagram))
    }

    fun onFormat(f: VideoFormat) {
        format = f
        waitingForKey = true
        sender.frameIntervalUs = 1_000_000L / f.fps.coerceAtLeast(1)
        rate.maxKbps = limit(if (rate.automatic) 0 else rate.maxKbps, f)
    }

    fun end(reason: String) {
        connection.send("ended", "reason" to reason)
        connection.finish()
    }

    /** Returns when the viewer is gone: true when it said so, false when the connection broke. */
    fun run(inbox: LinkedBlockingQueue<JsonObject>, closedType: String, onImage: (Long, Long) -> Unit): Boolean {
        while (true) {
            val m = inbox.poll(60, TimeUnit.SECONDS) ?: continue
            when (m.str("t")) {
                closedType -> return false
                "stop" -> return true
                "idr" -> hub.requestKeyFrame()
                "stats" -> onStats(m)
                "set" -> if (hub.isController(this)) onSet(m) else onWatcherSet(m)
                "clip" -> if (hub.isController(this) && !viewOnly && hub.allowClipboard) {
                    m.str("text")?.let { if (it.length <= 1_000_000) source.setClipboardText(it) }
                }
                "clipImage" -> if (hub.isController(this) && !viewOnly && hub.allowClipboard) {
                    onImage(m.long("transferId") ?: 0, m.long("size") ?: 0)
                }
                "text" -> if (hub.isController(this) && !viewOnly) m.str("text")?.let { source.typeText(it.take(10_000)) }
                "power" -> if (hub.isController(this)) m.str("action")?.let(source::power)
                "privacy" -> if (hub.isController(this)) source.privacy(m.bool("on") ?: false)
            }
        }
    }

    private fun onStats(m: JsonObject) {
        fun n(k: String) = (m.long(k) ?: 0).coerceAtLeast(0)
        val r = RateController.Report(
            n("framesOk"), n("framesLost"), n("shardsLost"), n("shardsTotal"),
            m.double("queueMs") ?: 0.0, m.double("decodeMs") ?: 0.0, m.double("rttMs") ?: 0.0,
        )
        lossPercent = if (r.shardsTotal > 0) r.shardsLost * 100.0 / r.shardsTotal else 0.0
        rate.onReport(r)
        sender.fecPercent = rate.fecPercent
        if (hub.isController(this)) hub.applyRate()
    }

    /** Watchers may only silence their own playback; every other setting is ignored. */
    private fun onWatcherSet(m: JsonObject) {
        m.bool("audio")?.let { sendsAudio = it && source.sendsAudio }
    }

    private fun onSet(m: JsonObject) {
        m.int("bitrateKbps")?.let {
            rate.automatic = m.bool("autoBitrate") ?: (it == 0)
            rate.maxKbps = limit(it, format)
            hub.applyRate()
        } ?: m.bool("autoBitrate")?.let { rate.automatic = it }
        m.int("fps")?.let { fps = it.coerceIn(10, 240); hub.applyFps() }
        m.str("displayId")?.let(source::selectDisplay)
        m.bool("audio")?.let { sendsAudio = it && source.sendsAudio }
        m.bool("viewOnly")?.let { on ->
            viewOnly = on
            if (on) source.input?.releaseAll()
        }
        m.bool("muteHost")?.let {
            muteHost = it
            hub.applyMute()
        }
        m.bool("lockOnEnd")?.let { lockOnEnd = it }
    }

    fun close() {
        closed = true
        synchronized(decoder) { decoder.releaseAll() }
        connection.finish()
    }

    /** Only the controlling viewer drives input, and never while it is view-only. */
    private inner class GuardedInput : InputTarget {
        private val target get() = if (hub.isController(this@HostPeer) && !viewOnly) source.input else null
        override fun pointerAbsolute(x: Int, y: Int) { target?.pointerAbsolute(x, y) }
        override fun pointerRelative(dx: Int, dy: Int) { target?.pointerRelative(dx, dy) }
        override fun button(button: Int, down: Boolean, x: Int, y: Int) { target?.button(button, down, x, y) }
        override fun wheel(vertical: Int, horizontal: Int) { target?.wheel(vertical, horizontal) }
        override fun key(virtualKey: Int, scanCode: Int, down: Boolean) { target?.key(virtualKey, scanCode, down) }
        override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) { target?.touch(pointer, phase, x, y, pressure) }
        override fun gamepad(pad: Int, state: PadState) { target?.gamepad(pad, state) }
        override fun system(action: Int) { target?.system(action) }
        override fun releaseAll() { target?.releaseAll() }
    }

    private companion object { const val TAG = "HostPeer" }
}
