package app.lumio.core

import java.io.IOException
import java.net.InetAddress
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

data class ViewerState(
    val phase: SessionPhase = SessionPhase.CONNECTING,
    val deviceName: String = "",
    val kind: DeviceKind = DeviceKind.PC,
    val fingerprint: String = "",
    val pairingCode: String? = null,
    val endReason: String? = null,
    val displays: List<DisplayInfo> = emptyList(),
    val displayId: String? = null,
    val caps: RemoteCaps = RemoteCaps(),
    val format: VideoFormat? = null,
    val hasPicture: Boolean = false,
    val audio: Boolean = false,
    val privacy: Boolean = false,
    val viewOnly: Boolean = false,
    /** True when this viewer joined to watch and cannot send any input or settings. */
    val watching: Boolean = false,
    val viewerCount: Int = 0,
    val controlling: Boolean = true,
    val muteHost: Boolean = false,
    val lockOnEnd: Boolean = false,
    val stats: SessionStats = SessionStats(),
    /** What the other side still waits for before it can show anything. */
    val waiting: String? = null,
)

/** What a session needs from the app. Callbacks come from the session thread. */
interface ViewerHooks {
    fun onCursor(shape: CursorShape) {}
    fun onClipboardText(text: String) {}
    fun onClipboardImage(png: ByteArray) {}
    fun onRumble(pad: Int, low: Int, high: Int) {}
    fun onNotice(text: String) {}
}

/**
 * One viewer session with its whole life: connect, pair, start, stream, reconnect, end.
 * Public methods may be called from any thread and never block on the network.
 */
class ViewerSession internal constructor(
    private val node: LumioNode,
    private val target: Target,
    request: StreamRequest,
    private val video: VideoSink,
    private val audioSink: AudioSink?,
    private val hooks: ViewerHooks,
) {
    internal class Target(val address: String, val port: Int, val fingerprint: String?, val name: String, val kind: DeviceKind)

    private class Ended(message: String) : Exception(message)

    private val _state = MutableStateFlow(ViewerState(deviceName = target.name, kind = target.kind, fingerprint = target.fingerprint.orEmpty()))
    val state: StateFlow<ViewerState> = _state.asStateFlow()

    private val inbox = LinkedBlockingQueue<JsonObject>()
    private val images = ImageAssembler { hooks.onClipboardImage(it) }
    private val thread = Thread({ run() }, "lumio-viewer")
    @Volatile private var request = request
    @Volatile private var connection: ControlConnection? = null
    @Volatile private var media: ViewerMedia? = null
    @Volatile private var closing = false
    private var audio: AudioReceiver? = null
    private var pinned = target.fingerprint
    private var everStreamed = false

    val audioReceiver: AudioReceiver? get() = audio

    internal fun start() {
        video.onKeyFrameNeeded = { media?.requireKeyFrame() }
        thread.isDaemon = true
        thread.start()
    }

    /** Ends the session. [state] becomes ENDED without a reason. */
    fun close() {
        if (closing) return
        closing = true
        connection?.let { it.send("stop"); it.finish() }
        inbox.put(CLOSED)
        thread.interrupt()
    }

    private fun run() {
        var reason: String? = null
        var attempt = 0
        var lostAt = 0L
        try {
            while (!closing) {
                try {
                    connectAndStream { attempt = 0; lostAt = 0 }
                } catch (e: IOException) {
                    if (closing) break
                    val text = describe(e)
                    Log.w(TAG, "connection lost: ${e.message}")
                    if (!everStreamed) { reason = text; break }
                    if (lostAt == 0L) lostAt = System.nanoTime()
                    if (System.nanoTime() - lostAt > RECONNECT_FOR_NS) { reason = text; break }
                    _state.update { it.copy(phase = SessionPhase.RECONNECTING, hasPicture = false, waiting = null) }
                    Thread.sleep(BACKOFF_MS[attempt.coerceAtMost(BACKOFF_MS.size - 1)])
                    attempt++
                } finally {
                    release()
                }
            }
        } catch (e: Ended) {
            reason = e.message
        } catch (_: InterruptedException) {
            Log.d(TAG, "session closed")
        } catch (e: Exception) {
            Log.e(TAG, "session failed", e)
            reason = "出现内部错误：${e.message}"
        } finally {
            // Before the decoder is stopped, which takes longer than a finger needs for the next tap on the same device.
            if (everStreamed && request.role != ViewerRole.WATCH) target.fingerprint?.let(node::onViewerLeaves)
            release()
            video.stop()
            _state.update { it.copy(phase = SessionPhase.ENDED, endReason = if (closing) null else reason, pairingCode = null) }
            node.onViewerEnded(this)
        }
    }

    private fun describe(e: IOException): String = when (e) {
        is java.net.ConnectException, is java.net.NoRouteToHostException -> "连不上对方，请确认对方已打开流光并在同一网络"
        is java.net.SocketTimeoutException -> "对方没有回应，请检查防火墙或网络"
        is java.net.UnknownHostException -> "地址不正确"
        is javax.net.ssl.SSLException -> "无法建立加密连接"
        else -> e.message?.takeIf { it.any { c -> c.code > 0x2E80 } } ?: "连接断开"
    }

    private fun release() {
        media?.close()
        media = null
        audioSink?.stop()
        connection?.let { if (closing) it.finish() else it.close("closed") }
        connection = null
        inbox.clear()
        images.reset()
    }

    private fun connectAndStream(onStreaming: () -> Unit) {
        if (!everStreamed) _state.update { it.copy(phase = SessionPhase.CONNECTING) }
        val socket = node.tls.connect(InetAddress.getByName(target.address), target.port)
        val c = try {
            ControlConnection(socket, "lumio-control")
        } catch (e: IOException) {
            socket.close()
            throw e
        }
        connection = c
        val fp = c.peerFingerprintHex
        if (pinned != null && pinned != fp) throw Ended("对方的身份与之前保存的不一致，已停止连接。如果对方重装过流光，请先移除这台设备再重新配对")
        c.trusted = node.trust.isTrusted(fp)
        c.start(object : ControlConnection.Listener {
            override fun onMessage(message: JsonObject) { inbox.put(message) }
            override fun onBinary(transferId: Long, offset: Long, data: ByteArray, at: Int, length: Int) =
                images.onBinary(transferId, offset, data, at, length)
            override fun onClosed(reason: String) { if (connection === c) inbox.put(CLOSED + ("reason" to reason)) }
        })
        c.send(node.hello("session"))
        var welcome = await(10_000, "welcome")
        if (welcome.str("id") != Identity.deviceId(fp)) throw Ended("对方的设备标识无效")
        val name = Discovery.cleanName(welcome.str("name"), welcome.str("id")!!)
        val kind = DeviceKind.of(welcome.str("kind"))
        _state.update { it.copy(deviceName = node.trust[fp]?.alias ?: name, kind = kind, fingerprint = fp) }
        // Both sides must know each other: a host that merely claims to trust us is not enough.
        if (welcome.bool("trusted") != true || !node.trust.isTrusted(fp)) {
            pair(c, fp)
            node.trust.put(KnownDevice(fp, name, node.trust[fp]?.alias, kind, welcome.str("os").orEmpty(), target.address, target.port, node.macOf(fp), System.currentTimeMillis()))
            node.publishDevices()
            c.trusted = true
            welcome = await(10_000, "welcome")
        }
        pinned = fp
        node.trust.update(fp) { it.copy(name = name, kind = kind, os = welcome.str("os").orEmpty(), address = target.address, port = target.port, mac = node.macOf(fp) ?: it.mac, lastSeen = System.currentTimeMillis()) }
        _state.update {
            it.copy(
                phase = if (everStreamed) SessionPhase.RECONNECTING else SessionPhase.STARTING, pairingCode = null,
                displays = DisplayInfo.listOf(welcome.list("displays")), caps = RemoteCaps.of(welcome.obj("caps")),
            )
        }
        val r = request
        c.send(
            "start", "mode" to r.mode.wire, "displayId" to r.displayId, "width" to r.width, "height" to r.height, "fps" to r.fps,
            "bitrateKbps" to r.bitrateKbps, "codecs" to r.codecs.map { it.wire }, "audio" to r.audio, "maxDatagram" to r.maxDatagram,
            "role" to r.role.wire,
        )
        val started = await(30_000, "started")
        begin(started)
        // A new connection starts with everything off on the other side.
        synchronized(wishes) {
            val wish = _state.value
            if (wish.viewOnly) c.send("set", "viewOnly" to true)
            if (wish.controlling && !wish.watching) {
                if (wish.muteHost) c.send("set", "muteHost" to true)
                if (wish.lockOnEnd) c.send("set", "lockOnEnd" to true)
            }
        }
        everStreamed = true
        onStreaming()
        stream(c)
    }

    private fun pair(c: ControlConnection, fp: String) {
        val nonce = Pairing.randomNonce()
        c.send("pair", "commit" to Pairing.encode(Pairing.commitment(nonce)))
        val hostNonce = Pairing.decode(await(15_000, "pairNonce").str("nonce"), 32) ?: throw Ended("配对数据无效")
        c.send("pairReveal", "nonce" to Pairing.encode(nonce))
        val code = Pairing.code(node.identity.fingerprintBytes, fp.hexToBytes(), nonce, hostNonce)
        _state.update { it.copy(phase = SessionPhase.PAIRING, pairingCode = code) }
        val result = await(95_000, "pairResult")
        if (result.bool("ok") != true) throw Ended(result.str("reason")?.take(120)?.ifBlank { null } ?: "对方拒绝了配对")
    }

    private fun await(timeoutMs: Long, type: String): JsonObject {
        var end = System.nanoTime() + timeoutMs * 1_000_000
        while (true) {
            val m = inbox.poll((end - System.nanoTime()).coerceAtLeast(0), TimeUnit.NANOSECONDS) ?: throw Ended("对方没有回应")
            when (m.str("t")) {
                type -> return m
                CLOSED_TYPE -> throw IOException(m.str("reason") ?: "连接断开")
                // Somebody has to agree over there; that takes longer than a machine needs.
                "waiting" -> {
                    end = System.nanoTime() + (CAST_WAIT_MS + 15_000) * 1_000_000
                    _state.update { it.copy(waiting = m.str("message")?.take(120)) }
                }
                "failed" -> throw Ended(m.str("message")?.take(200) ?: "对方无法开始投屏")
                "ended" -> throw Ended(m.str("reason")?.take(200) ?: "对方结束了会话")
                "pairResult" -> if (m.bool("ok") != true) throw Ended(m.str("reason")?.take(120)?.ifBlank { null } ?: "对方拒绝了配对")
            }
        }
    }

    private fun formatOf(m: JsonObject): VideoFormat? {
        val codec = VideoCodec.of(m.str("codec")) ?: return null
        val w = m.int("width")?.takeIf { it in 16..16384 } ?: return null
        val h = m.int("height")?.takeIf { it in 16..16384 } ?: return null
        return VideoFormat(codec, w, h, m.int("fps")?.coerceIn(1, 480) ?: 60, m.int("bitrateKbps") ?: 0)
    }

    private fun begin(m: JsonObject) {
        val format = formatOf(m) ?: throw Ended("对方发来的画面格式无效")
        val key = Pairing.decode(m.str("key"), 16) ?: throw Ended("会话数据无效")
        val salt = Pairing.decode(m.str("salt"), 4) ?: throw Ended("会话数据无效")
        val port = m.int("udpPort")?.takeIf { it in 1..65535 } ?: throw Ended("会话数据无效")
        val stream = ((m.long("sessionId") ?: throw Ended("会话数据无效")) and 0xFFFF).toInt()
        cursors.clear()
        video.configure(format)
        // Always there: the other side may begin to send sound later, when it is wanted.
        val receiver = AudioReceiver()
        audio = receiver
        receiver.muted = !request.audio
        if (m.obj("audio") == null) receiver.onFirst = { audioSink?.start(receiver) }
        val link = ViewerMedia(
            InetAddress.getByName(target.address), port, stream, key, salt, video, receiver,
            onKeyFrameNeeded = { good -> connection?.send("idr", "lastGood" to good) },
            onFirstFrame = { _state.update { it.copy(hasPicture = true, phase = SessionPhase.STREAMING) } },
        )
        link.setTiming(connection?.rttUs ?: 0, format.fps)
        media = link
        link.start()
        if (m.obj("audio") != null) audioSink?.start(receiver)
        _state.update {
            it.copy(
                phase = SessionPhase.STREAMING, format = format, displayId = m.str("displayId"), audio = request.audio, waiting = null,
                caps = m.obj("caps")?.let(RemoteCaps::of) ?: it.caps, pairingCode = null,
                watching = request.role == ViewerRole.WATCH, controlling = request.role != ViewerRole.WATCH,
                viewerCount = maxOf(it.viewerCount, 1),
            )
        }
    }

    private fun stream(c: ControlConnection) {
        var last = media!!.totals()
        var lastAt = System.nanoTime()
        while (!closing) {
            val wait = lastAt + 1_000_000_000 - System.nanoTime()
            val m = inbox.poll(wait.coerceAtLeast(0), TimeUnit.NANOSECONDS)
            if (m != null) handle(m)
            val now = System.nanoTime()
            if (now - lastAt < 1_000_000_000) continue
            val link = media ?: continue
            val t = link.totals()
            val seconds = (now - lastAt) / 1e9
            lastAt = now
            val d = video.stats()
            val rttMs = c.rttUs / 1000.0
            val lost = (t.shardsLost - last.shardsLost).coerceAtLeast(0)
            val total = t.shardsTotal - last.shardsTotal
            c.send(
                "stats", "framesOk" to t.framesOk - last.framesOk, "framesLost" to t.framesLost - last.framesLost, "shardsLost" to lost,
                "shardsTotal" to total, "recovered" to t.recovered - last.recovered, "decodeMs" to d.decodeMs, "queueMs" to d.renderMs,
                "renderFps" to d.fps, "rttMs" to rttMs,
            )
            val format = _state.value.format
            link.setTiming(c.rttUs, format?.fps ?: 60)
            _state.update {
                it.copy(
                    stats = SessionStats(
                        d.fps, (t.bytes - last.bytes) * 8 / 1e6 / seconds, rttMs, t.hostMs, rttMs / 2 + t.assembleMs, d.decodeMs, d.renderMs,
                        if (total > 0) lost * 100.0 / total else 0.0, t.recovered, format, d.name,
                    ),
                )
            }
            last = t
        }
    }

    /** A picture comes only the first time its number is used. */
    private val cursors = HashMap<Int, ByteArray>()

    private fun cursorPicture(id: Int, text: String?): ByteArray? {
        if (text == null) return cursors[id]
        val png = runCatching { java.util.Base64.getDecoder().decode(text) }.getOrNull() ?: return cursors[id]
        if (cursors.size >= 256) cursors.clear()
        cursors[id] = png
        return png
    }

    private fun handle(m: JsonObject) {
        when (m.str("t")) {
            CLOSED_TYPE -> if (!closing) throw IOException(m.str("reason") ?: "连接断开")
            "ended" -> throw Ended(m.str("reason")?.take(200)?.ifBlank { null } ?: "对方结束了会话")
            "failed" -> hooks.onNotice(m.str("message")?.take(200) ?: "操作没有成功")
            "config" -> formatOf(m)?.let { f ->
                if (f != _state.value.format) {
                    video.configure(f)
                    media?.setTiming(connection?.rttUs ?: 0, f.fps)
                }
                _state.update { it.copy(format = f, displayId = m.str("displayId") ?: it.displayId, caps = m.obj("caps")?.let(RemoteCaps::of) ?: it.caps) }
            }
            "displays" -> _state.update { it.copy(displays = DisplayInfo.listOf(m.list("displays").ifEmpty { m.list("list") })) }
            "cursor" -> hooks.onCursor(
                CursorShape(
                    m.bool("visible") ?: true, m.int("id") ?: 0, m.int("hotX") ?: 0, m.int("hotY") ?: 0, m.int("width") ?: 0, m.int("height") ?: 0,
                    cursorPicture(m.int("id") ?: 0, m.str("png")),
                ),
            )
            "clip" -> if (!_state.value.viewOnly && node.config.allowClipboard) m.str("text")?.let(hooks::onClipboardText)
            "clipImage" -> if (!_state.value.viewOnly && node.config.allowClipboard) images.begin(m.long("transferId") ?: 0, m.long("size") ?: 0)
            "rumble" -> hooks.onRumble(m.int("pad") ?: 0, m.int("low") ?: 0, m.int("high") ?: 0)
            "viewers" -> {
                val controlling = m.bool("controlling") ?: !_state.value.watching
                _state.update {
                    it.copy(
                        viewerCount = (m.int("count") ?: it.viewerCount).coerceIn(0, 4),
                        controlling = controlling, watching = !controlling,
                    )
                }
            }
        }
    }

    // ------------------------------------------------------------ input

    private inline fun input(action: InputEncoder.() -> Unit) {
        val s = _state.value
        if (s.phase == SessionPhase.STREAMING && !s.viewOnly && s.controlling && !s.watching && s.caps.input) media?.input?.action()
    }

    fun pointerAbsolute(u: Double, v: Double) = input { pointerAbsolute(wire(u), wire(v)) }
    fun pointerRelative(dx: Int, dy: Int) = input { pointerRelative(dx, dy) }
    /** Negative coordinates: at the current position. */
    fun button(button: Int, down: Boolean, u: Double = -1.0, v: Double = -1.0) =
        input { if (u < 0) button(button, down) else button(button, down, wire(u).coerceAtMost(65534), wire(v)) }
    fun wheel(vertical: Int, horizontal: Int) = input { wheel(vertical, horizontal) }
    fun key(virtualKey: Int, scanCode: Int, down: Boolean) = input { key(virtualKey, scanCode, down) }
    fun touch(pointer: Int, phase: TouchPhase, u: Double, v: Double, pressure: Double) =
        input { touch(pointer, phase, wire(u), wire(v), (pressure.coerceIn(0.0, 1.0) * 65535).toInt()) }
    fun gamepad(pad: Int, state: PadState) = input { gamepad(pad, state) }
    fun system(action: Int) = input { system(action) }
    fun releaseAll() = input { releaseAll() }

    /** Presses the keys in order and releases them in reverse. */
    fun chord(vararg virtualKeys: Int) {
        for (k in virtualKeys) key(k, 0, true)
        for (k in virtualKeys.reversed()) key(k, 0, false)
    }

    private fun wire(v: Double) = (v.coerceIn(0.0, 1.0) * 65535).toInt()

    // ------------------------------------------------------------ control

    fun sendText(text: String) {
        val s = _state.value
        if (text.isEmpty() || s.viewOnly || s.watching || !s.controlling) return
        connection?.send("text", "text" to text)
    }

    fun sendClipboardText(text: String) {
        val s = _state.value
        if (s.phase == SessionPhase.STREAMING && node.config.allowClipboard && s.caps.clipboard && !s.viewOnly && !s.watching && text.length <= 1_000_000)
            connection?.send("clip", "kind" to "text", "text" to text)
    }

    fun sendClipboardImage(png: ByteArray) {
        val s = _state.value
        val c = connection ?: return
        if (s.phase == SessionPhase.STREAMING && node.config.allowClipboard && s.caps.clipboard && !s.viewOnly && !s.watching) sendImage(c, png)
    }

    /** A wish and the message about it belong together, also while a reconnect sends all of them again. */
    private val wishes = Any()

    /** Blocks input and clipboard while the picture goes on. */
    fun setViewOnly(on: Boolean) {
        if (on) releaseAll()
        synchronized(wishes) { _state.update { it.copy(viewOnly = on) }; connection?.send("set", "viewOnly" to on) }
    }

    /** Keeps the local speakers of the host silent while its sound still reaches this viewer. */
    fun setMuteHost(on: Boolean) {
        val s = _state.value
        if (!s.controlling || s.watching) return
        synchronized(wishes) { _state.update { it.copy(muteHost = on) }; connection?.send("set", "muteHost" to on) }
    }

    /** Asks the host to lock when this viewer's session ends, if it allows power actions. */
    fun setLockOnEnd(on: Boolean) {
        val s = _state.value
        if (!s.controlling || s.watching) return
        synchronized(wishes) { _state.update { it.copy(lockOnEnd = on) }; connection?.send("set", "lockOnEnd" to on) }
    }

    fun setBitrate(kbps: Int) {
        if (!canChangeStream()) return
        request = request.copy(bitrateKbps = kbps)
        connection?.send("set", "bitrateKbps" to kbps, "autoBitrate" to (kbps == 0))
    }

    fun setFps(fps: Int) {
        if (!canChangeStream()) return
        request = request.copy(fps = fps)
        connection?.send("set", "fps" to fps)
    }

    fun setAudio(on: Boolean) {
        request = request.copy(audio = on)
        audio?.muted = !on
        connection?.send("set", "audio" to on)
        _state.update { it.copy(audio = on) }
    }

    fun selectDisplay(id: String) {
        if (!canChangeStream()) return
        request = request.copy(displayId = id)
        connection?.send("set", "displayId" to id)
    }

    fun power(action: String) {
        if (!canChangeStream()) return
        connection?.send("power", "action" to action)
    }

    fun setPrivacy(on: Boolean) {
        if (!canChangeStream()) return
        connection?.send("privacy", "on" to on)
        _state.update { it.copy(privacy = on) }
    }

    private fun canChangeStream(): Boolean {
        val s = _state.value
        return s.phase == SessionPhase.STREAMING && s.controlling && !s.watching
    }

    companion object {
        private const val TAG = "ViewerSession"
        private const val CLOSED_TYPE = " closed"
        private val CLOSED: JsonObject = mapOf("t" to CLOSED_TYPE)
        private const val RECONNECT_FOR_NS = 45_000_000_000L
        private val BACKOFF_MS = longArrayOf(200, 400, 800, 1500, 2000)
    }
}

/** Collects a clipboard picture from type 2 frames. */
internal class ImageAssembler(private val onImage: (ByteArray) -> Unit) {
    private var id = -1L
    private var data: ByteArray? = null
    private var filled = 0
    // Binary frames travel on the same reader thread as the announcement, while the host loop
    // handles the announcement asynchronously. Keep an early prefix until begin() arrives.
    private var earlyId = -1L
    private var earlyOffset = 0L
    private var earlyData: ByteArray? = null
    private var earlySize = 0

    @Synchronized
    fun begin(transferId: Long, size: Long) {
        id = transferId
        filled = 0
        data = if (size in 1..MAX_IMAGE) ByteArray(size.toInt()) else null
        val early = if (earlyId == transferId) earlyData else null
        val have = if (earlyId == transferId) earlySize else 0
        earlyId = -1L
        earlyOffset = 0L
        earlyData = null
        earlySize = 0
        val destination = data
        if (early != null && destination != null && have > 0) {
            val prefix = minOf(have, destination.size)
            System.arraycopy(early, 0, destination, 0, prefix)
            filled = prefix
            if (filled == destination.size) {
                data = null
                if (destination.size > 8 && destination.u32(0) == 0x89504E47.toInt()) onImage(destination)
            }
        }
    }

    fun onBinary(transferId: Long, offset: Long, bytes: ByteArray, at: Int, length: Int) {
        val whole = synchronized(this) {
            val d = data
            if (d == null) {
                if (earlyId != transferId) {
                    if (offset != 0L || length <= 0 || length.toLong() > MAX_IMAGE) return
                    earlyId = transferId
                    earlyOffset = 0L
                    earlyData = ByteArray(0)
                    earlySize = 0
                }
                val old = earlyData ?: return
                if (offset != earlyOffset || earlySize.toLong() + length > MAX_IMAGE) return
                val next = old.copyOf(earlySize + length)
                System.arraycopy(bytes, at, next, earlySize, length)
                earlyData = next
                earlySize += length
                earlyOffset += length
                return
            }
            if (transferId != id || offset != filled.toLong() || filled + length > d.size) return
            System.arraycopy(bytes, at, d, filled, length)
            filled += length
            if (filled < d.size) return
            data = null
            d
        }
        // Only PNG is accepted, checked by its signature.
        if (whole.size > 8 && whole.u32(0) == 0x89504E47.toInt()) onImage(whole)
    }

    @Synchronized
    fun reset() { data = null }

    companion object { const val MAX_IMAGE = 32L * 1024 * 1024 }
}

private val imageIds = java.util.concurrent.atomic.AtomicInteger(1)

/** Sends a clipboard picture without holding up the caller. */
internal fun sendImage(c: ControlConnection, png: ByteArray) {
    if (png.size > ImageAssembler.MAX_IMAGE) return
    Thread({
        val id = imageIds.getAndIncrement().toLong()
        try {
            c.sendNow(mapOf("t" to "clipImage", "transferId" to id, "size" to png.size, "mime" to "image/png"))
            val chunk = 64 * 1024
            val frame = ByteArray(ControlConnection.BINARY_ROOM + chunk)
            var at = 0
            while (at < png.size) {
                val n = minOf(chunk, png.size - at)
                System.arraycopy(png, at, frame, ControlConnection.BINARY_ROOM, n)
                c.sendBinary(id, at.toLong(), frame, n)
                at += n
            }
        } catch (e: IOException) {
            Log.w("Clipboard", "picture not sent: ${e.message}")
        }
    }, "lumio-clip-image").start()
}
