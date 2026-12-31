package app.lumio.cast.service

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.BitmapFactory
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.SystemClock
import android.provider.MediaStore
import android.util.DisplayMetrics
import android.view.Display
import android.view.KeyEvent
import android.view.Surface
import androidx.core.content.ContextCompat
import app.lumio.cast.media.CodecSupport
import app.lumio.cast.media.mime
import app.lumio.core.DisplayInfo
import app.lumio.core.HostOutput
import app.lumio.core.HostRefused
import app.lumio.core.HostSource
import app.lumio.core.InputTarget
import app.lumio.cast.shell.DirectInput
import app.lumio.cast.shell.ShellControl
import app.lumio.core.Log
import app.lumio.core.OpusPacketEncoder
import app.lumio.core.RemoteCaps
import app.lumio.core.StreamRequest
import app.lumio.core.SystemAction
import app.lumio.core.VideoCodec
import app.lumio.core.VideoFormat
import app.lumio.core.automaticBitrateKbps
import app.lumio.core.nowUs
import java.io.ByteArrayOutputStream
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Android host source: MediaProjection -> hardware surface encoder (low-latency, CBR, a key frame at
 * least every second) and optional playback-audio capture encoded to Opus. Screen capture never
 * starts from the network: the activity has already obtained a fresh consent token and started the
 * foreground service with its mediaProjection type before attaching the projection here.
 */
class ScreenCastSource(
    private val context: Context,
    private val controlEnabled: () -> Boolean,
    private val limits: () -> CastLimits = { CastLimits() },
) : HostSource {
    private val lock = Any()
    private val main = Handler(Looper.getMainLooper())
    private val dpi by lazy { context.resources.displayMetrics.densityDpi }
    private val generation = AtomicInteger(0)

    @Volatile private var projection: MediaProjection? = null
    private var projectionCallback: MediaProjection.Callback? = null
    private var displayListener: DisplayManager.DisplayListener? = null
    private var encoder: MediaCodec? = null
    private var inputSurface: Surface? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var encoderThread: HandlerThread? = null
    private var encoderHandler: Handler? = null
    private var codecConfig: ByteArray = ByteArray(0)
    private var format: VideoFormat? = null
    private var request: StreamRequest? = null
    private var output: HostOutput? = null
    private var sourceW = 0
    private var sourceH = 0
    private var running = false
    /** Nobody watches, but the virtual display is kept: Android 14 and later allow only one for each consent. */
    private var resting = false
    private var restUntil = 0L
    private val restOver = Runnable {
        synchronized(lock) {
            if (!resting) return@Runnable
            stopInternalLocked()
        }
        Log.i(TAG, "nobody came back, the capture ends")
        onStopped?.invoke()
    }
    private var audio: AudioCapture? = null
    private val notes = context.getSharedPreferences("lumio-capture", Context.MODE_PRIVATE)
    /** On disk as well: when the app is ended while the speaker is off, the next start switches it on again. */
    private var speakerMutedByUs: Boolean
        get() = notes.getBoolean("muted", false)
        set(value) { notes.edit().putBoolean("muted", value).commit() }

    init { if (speakerMutedByUs) setSpeakerMuted(false) }

    @Volatile override var sendsAudio: Boolean = false
        private set

    /** Set by the foreground service: stop hosting when the capture ends for any reason. */
    var onStopped: (() -> Unit)? = null

    private fun panel(): Pair<Int, Int> {
        val dm = DisplayMetrics()
        try {
            @Suppress("DEPRECATION")
            context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)?.getRealMetrics(dm)
        } catch (_: Exception) {
            dm.setTo(context.resources.displayMetrics)
        }
        return dm.widthPixels.coerceAtLeast(160) to dm.heightPixels.coerceAtLeast(160)
    }

    private fun panelHz(): Int {
        val hz = try {
            @Suppress("DEPRECATION")
            context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)?.refreshRate ?: 60f
        } catch (_: Exception) { 60f }
        return hz.roundToInt().coerceIn(24, 240)
    }

    override fun displays(): List<DisplayInfo> {
        val (w, h) = panel()
        return listOf(DisplayInfo("phone", "本机屏幕", w, h, panelHz(), primary = true, virtual = false))
    }

    override fun caps(): RemoteCaps = RemoteCaps(
        input = input != null, touch = input != null, pad = false, clipboard = true, files = true,
        privacy = false, extend = false, power = input != null, audio = true,
    )

    override val input: InputTarget?
        get() = chosen().also { now ->
            val before = lastInput.getAndSet(now)
            // Whatever was held through the other way, or before control was switched off, is let go.
            if (before !== now) before?.releaseAll()
        }

    private val lastInput = java.util.concurrent.atomic.AtomicReference<InputTarget?>()

    private fun chosen(): InputTarget? = when {
            !controlEnabled() -> null
            // Real events from the helper follow at once and reach every app; the accessibility service is the way without it.
            ShellControl.available.value -> direct
            else -> LumioAccessibilityService.current
        }

    private val direct = DirectInput(::panel, ShellControl::inject, ShellControl::openNotifications)

    /** Attach the consent token obtained by this session; must only be called after startForeground. */
    fun attachProjection(mp: MediaProjection) {
        synchronized(lock) { projection = mp }
    }

    private fun targetFormat(c: VideoCodec, req: StreamRequest, sw: Int, sh: Int): VideoFormat {
        val limit = limits()
        val scale = limit.scale(req.width, req.height, sw, sh)
        var w = (sw * scale).roundToInt().let { it - (it and 1) }
        var h = (sh * scale).roundToInt().let { it - (it and 1) }
        w = w.coerceIn(160, 4096); h = h.coerceIn(160, 4096)
        val fps = limit.fps(req.fps, panelHz())
        val kbps = if (req.bitrateKbps > 0) req.bitrateKbps else automaticBitrateKbps(c, w, h, fps)
        return VideoFormat(c, w, h, fps, kbps)
    }

    override fun start(request: StreamRequest, viewerName: String, output: HostOutput): VideoFormat {
        synchronized(lock) {
            if (running) throw HostRefused("busy", "这台设备已经在投屏")
            val mp = projection ?: throw HostRefused("consent", "需要重新允许录屏")
            val candidates = request.codecs.filter { it in CodecSupport.encodable }
                .ifEmpty { listOf(VideoCodec.H264).filter { c -> CodecSupport.encoders(c).isNotEmpty() } }
            if (candidates.isEmpty()) throw HostRefused("encoder", "这台设备没有可用的视频编码器")
            val (sw, sh) = panel()

            val thread = HandlerThread("lumio-encoder").also { it.start() }
            encoderThread = thread
            encoderHandler = Handler(thread.looper)
            val gen = generation.incrementAndGet()
            var started: Triple<VideoFormat, MediaCodec, Surface>? = null
            var failure: Exception? = null
            for (codec in candidates) {
                val wanted = targetFormat(codec, request, sw, sh)
                var fresh: MediaCodec? = null
                try {
                    fresh = createEncoder(codec, wanted, gen)
                    val input = fresh.createInputSurface()
                    fresh.start()
                    started = Triple(wanted, fresh, input)
                    break
                } catch (e: Exception) {
                    Log.w(TAG, "cannot start the ${codec.wire} encoder: ${e.message}", e)
                    failure = e
                    try { fresh?.release() } catch (_: Exception) {}
                }
            }
            if (started == null) {
                thread.quitSafely(); encoderThread = null; encoderHandler = null
                throw HostRefused("encoder", "无法启动屏幕编码：${failure?.message ?: "编码器不可用"}")
            }
            val (f, enc, surface) = started
            val c = f.codec
            this.request = request
            this.output = output
            this.format = f
            this.sourceW = sw; this.sourceH = sh
            this.encoder = enc
            this.inputSurface = surface
            this.codecConfig = ByteArray(0)
            try {
                val cb = object : MediaProjection.Callback() {
                    override fun onStop() {
                        val lost = synchronized(lock) {
                            if (!running) false else {
                                val msg = "系统结束了屏幕共享"
                                stopInternalLocked()
                                main.post { output.onFault(msg); onStopped?.invoke() }
                                true
                            }
                        }
                        if (!lost) Log.i(TAG, "projection callback after capture stopped")
                    }

                    override fun onCapturedContentResize(width: Int, height: Int) {
                        if (width > 0 && height > 0) main.post { resized(width, height) }
                    }
                }
                projectionCallback = cb
                mp.registerCallback(cb, main)
                try {
                    val kept = virtualDisplay
                    if (kept != null) {
                        kept.resize(f.width, f.height, dpi)
                        kept.surface = surface
                    } else {
                        val vd = mp.createVirtualDisplay("Lumio", f.width, f.height, dpi,
                            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface, null, main)
                        virtualDisplay = vd ?: throw IllegalStateException("屏幕镜像未能创建")
                    }
                    resting = false
                    main.removeCallbacks(restOver)
                } catch (e: Exception) {
                    Log.w(TAG, "no virtual display: ${e.message}", e)
                    unregisterProjectionCallbackLocked()
                    releaseEncoderLocked()
                    this.request = null; this.output = null; this.format = null; sourceW = 0; sourceH = 0
                    // This consent is used up. The next viewer must lead to a new question, not to the same failure.
                    main.post { onStopped?.invoke() }
                    throw HostRefused("capture", "对方的系统没有允许采集屏幕，请重新连接，并在对方设备上同意投屏")
                }
                running = true
                if (Build.VERSION.SDK_INT < 34) {
                    val dm = context.getSystemService(DisplayManager::class.java)
                    val l = object : DisplayManager.DisplayListener {
                        override fun onDisplayAdded(displayId: Int) = Unit
                        override fun onDisplayRemoved(displayId: Int) = Unit
                        override fun onDisplayChanged(displayId: Int) {
                            if (displayId == Display.DEFAULT_DISPLAY) {
                                val (w, h) = panel()
                                main.post { resized(w, h) }
                            }
                        }
                    }
                    displayListener = l
                    try { dm.registerDisplayListener(l, main) } catch (_: Exception) { displayListener = null }
                }
            } catch (e: Exception) {
                if (encoder != null) {
                    unregisterProjectionCallbackLocked()
                    releaseEncoderLocked()
                }
                this.request = null; this.output = null; this.format = null; sourceW = 0; sourceH = 0
                throw if (e is HostRefused) e else HostRefused("capture", e.message ?: "无法开始屏幕采集")
            }
            Log.i(TAG, "capture started for $viewerName: ${c.wire} ${f.width}x${f.height}@${f.fps} ${f.bitrateKbps}kbps")
            // Also for a viewer that began silent: it may want sound later. Until then nothing is sent to it.
            if (limits().audio) startAudioLocked(mp, output)
            return f
        }
    }

    private fun buildFormat(c: VideoCodec, f: VideoFormat, attempt: Int): MediaFormat {
        val m = MediaFormat.createVideoFormat(c.mime, f.width, f.height)
        m.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
        m.setInteger(MediaFormat.KEY_BIT_RATE, f.bitrateKbps * 1000)
        m.setInteger(MediaFormat.KEY_FRAME_RATE, f.fps)
        m.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
        // A picture is repeated only after a real pause: it pushes the last one out of the encoder. With the length of a single
        // frame every picture that came a little late was sent twice, 146 a second on a 120 Hz screen.
        if (attempt == 0) m.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, max(40_000L, 3_000_000L / f.fps))
        // Dropped before the encoder, so that no picture is missing that a later one refers to.
        if (attempt < 2) m.setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, f.fps.toFloat())
        if (attempt == 0) {
            m.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
            if (Build.VERSION.SDK_INT >= 29) m.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
            if (Build.VERSION.SDK_INT >= 30) m.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        } else if (attempt == 1) {
            m.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
        }
        return m
    }

    private fun createEncoder(c: VideoCodec, f: VideoFormat, gen: Int): MediaCodec {
        val handler = encoderHandler ?: throw IllegalStateException("encoder thread is not ready")
        var last: Throwable? = null
        val infos = CodecSupport.encoders(c)
        // Prefer encoders that are hardware accelerated; the list is ordered that way already.
        for (info in infos) {
            for (attempt in 0..2) {
                var codec: MediaCodec? = null
                try {
                    codec = MediaCodec.createByCodecName(info.name)
                    codec.setCallback(encoderCallback(codec, gen), handler)
                    codec.configure(buildFormat(c, f, attempt), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                    Log.i(TAG, "encoder ${info.name} mode=$attempt ${c.wire} ${f.width}x${f.height}@${f.fps}")
                    return codec
                } catch (t: Throwable) {
                    last = t
                    try { codec?.release() } catch (_: Exception) {}
                }
            }
        }
        throw IllegalStateException(last?.message ?: "没有可用的视频编码器")
    }

    private fun encoderCallback(enc: MediaCodec, gen: Int) = object : MediaCodec.Callback() {
        override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
            // Surface input: no byte buffers are handed to the encoder by us.
        }

        override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
            if (gen != generation.get()) return
            try {
                if (info.size > 0) {
                    val buf = codec.getOutputBuffer(index)
                    if (buf != null) {
                        buf.position(info.offset)
                        buf.limit(info.offset + info.size)
                        val bytes = ByteArray(info.size)
                        buf.get(bytes)
                        val config = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                        if (config) {
                            val params = extractParameterSets(format?.codec ?: VideoCodec.H264, bytes)
                            if (params.isNotEmpty()) codecConfig = params
                        } else {
                            val key = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0
                            val out = output
                            if (out != null) {
                                val data = if (key && codecConfig.isNotEmpty()) codecConfig + bytes else bytes
                                out.onVideo(data, data.size, key, nowUs())
                            }
                        }
                    }
                }
                codec.releaseOutputBuffer(index, false)
            } catch (e: Exception) {
                Log.w(TAG, "encoder output: ${e.message}")
                onEncoderFailure("视频编码中断：${e.message ?: "未知错误"}")
            }
        }

        override fun onOutputFormatChanged(codec: MediaCodec, fmt: MediaFormat) {
            if (gen != generation.get()) return
            try {
                val joined = ByteArrayOutputStream()
                for (k in listOf("csd-0", "csd-1", "csd-2")) {
                    val b = fmt.getByteBuffer(k) ?: continue
                    val dup = b.duplicate()
                    val arr = ByteArray(dup.remaining())
                    dup.get(arr)
                    joined.write(arr)
                }
                if (joined.size() > 0) codecConfig = joined.toByteArray()
            } catch (e: Exception) {
                Log.w(TAG, "encoder csd: ${e.message}")
            }
            // A rebuilt encoder also reports its new dimensions; subscribers are told by rebuild().
        }

        override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
            Log.w(TAG, "encoder error ${e.errorCode}: ${e.message}")
            if (gen == generation.get()) onEncoderFailure("视频编码器出错，投屏已停止")
        }
    }

    private fun extractParameterSets(c: VideoCodec, bytes: ByteArray): ByteArray {
        return try {
            val sets = app.lumio.core.ParameterSets.of(c, bytes, bytes.size)
            val out = ByteArrayOutputStream()
            for (s in sets) out.write(s)
            out.toByteArray()
        } catch (_: Exception) { bytes }
    }

    private fun onEncoderFailure(message: String) {
        main.post {
            val out: HostOutput?
            synchronized(lock) {
                if (!running) return@post
                out = output
                stopInternalLocked()
            }
            out?.onFault(message)
            onStopped?.invoke()
        }
    }

    /** From the display: it also reports every change of its refresh rate, which needs no new encoder. */
    private fun resized(width: Int, height: Int) {
        synchronized(lock) { if (width == sourceW && height == sourceH) return }
        rebuild(width, height)
    }

    /** Rebuild the encoder when the captured display changes orientation or content size. */
    private fun rebuild(width: Int, height: Int) {
        var oldCodec: MediaCodec? = null
        var oldSurface: Surface? = null
        synchronized(lock) {
            if (!running) return
            val req = request ?: return
            val c = format?.codec ?: return
            val f = targetFormat(c, req, width, height)
            // The bit rate changes all the time and needs no new encoder.
            if (width == sourceW && height == sourceH && f.copy(bitrateKbps = 0) == format?.copy(bitrateKbps = 0)) return
            try {
                val gen = generation.incrementAndGet()
                val fresh = createEncoder(c, f, gen)
                val surf = fresh.createInputSurface()
                fresh.start()
                oldCodec = encoder
                oldSurface = inputSurface
                encoder = fresh
                inputSurface = surf
                format = f
                sourceW = width; sourceH = height
                codecConfig = ByteArray(0)
                virtualDisplay?.resize(f.width, f.height, dpi)
                virtualDisplay?.setSurface(surf)
                output?.onFormat(f)
                Log.i(TAG, "capture resized to ${width}x${height}, sent as ${f.width}x${f.height}")
            } catch (e: Exception) {
                Log.w(TAG, "rebuild failed: ${e.message}", e)
                val out = output
                stopInternalLocked()
                out?.onFault("屏幕旋转后无法继续编码")
                main.post { onStopped?.invoke() }
            }
        }
        try { oldCodec?.stop() } catch (_: Exception) {}
        try { oldCodec?.release() } catch (_: Exception) {}
        try { oldSurface?.release() } catch (_: Exception) {}
    }

    private fun startAudioLocked(mp: MediaProjection, out: HostOutput) {
        try {
            val a = AudioCapture(mp, out)
            audio = a
            sendsAudio = true
            a.start()
            Log.i(TAG, "playback audio capture started")
        } catch (e: Exception) {
            sendsAudio = false
            audio = null
            Log.w(TAG, "audio capture unavailable: ${e.message}")
        }
    }

    private fun unregisterProjectionCallbackLocked() {
        val cb = projectionCallback
        projectionCallback = null
        if (cb != null) try { projection?.unregisterCallback(cb) } catch (_: Exception) {}
        val l = displayListener
        displayListener = null
        if (l != null) try { context.getSystemService(DisplayManager::class.java).unregisterDisplayListener(l) } catch (_: Exception) {}
    }

    private fun releaseEncoderLocked(keepDisplay: Boolean = false) {
        generation.incrementAndGet()
        val vd = virtualDisplay
        if (keepDisplay) {
            // Without a surface nothing is drawn any more.
            try { vd?.surface = null } catch (e: Exception) { Log.w(TAG, "display rests: ${e.message}") }
        } else {
            virtualDisplay = null
            resting = false
            main.removeCallbacks(restOver)
        }
        val s = inputSurface; inputSurface = null
        val e = encoder; encoder = null
        val a = audio; audio = null
        sendsAudio = false
        codecConfig = ByteArray(0)
        if (a != null) try { a.stop() } catch (e: Exception) { Log.w(TAG, "audio stop: ${e.message}") }
        if (vd != null && !keepDisplay) try { vd.release() } catch (_: Exception) {}
        if (e != null) {
            try { e.stop() } catch (_: Exception) {}
            try { e.release() } catch (_: Exception) {}
        }
        if (s != null) try { s.release() } catch (_: Exception) {}
        val t = encoderThread; encoderThread = null
        encoderHandler = null
        if (t != null) t.quitSafely()
    }

    private fun stopInternalLocked(keepDisplay: Boolean = false) {
        if (speakerMutedByUs) {
            try {
                context.getSystemService(AudioManager::class.java)
                    ?.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
            } catch (_: Exception) {}
            speakerMutedByUs = false
        }
        if (!running && encoder == null && audio == null && virtualDisplay == null) return
        running = false
        unregisterProjectionCallbackLocked()
        releaseEncoderLocked(keepDisplay)
        request = null
        output = null
        format = null
        sourceW = 0; sourceH = 0
    }

    override fun stop() {
        synchronized(lock) { stopInternalLocked() }
        main.post { onStopped?.invoke() }
    }

    override fun restExpired(): Boolean = synchronized(lock) { resting && SystemClock.elapsedRealtime() > restUntil }

    override fun rest(ms: Long) {
        synchronized(lock) {
            if (running && projection != null && virtualDisplay != null) {
                stopInternalLocked(keepDisplay = true)
                resting = true
                restUntil = SystemClock.elapsedRealtime() + ms
                main.removeCallbacks(restOver)
                main.postDelayed(restOver, ms)
                Log.i(TAG, "capture rests for $ms ms")
                return
            }
        }
        stop()
    }

    override fun setSpeakerMuted(on: Boolean) {
        synchronized(lock) {
            val am = context.getSystemService(AudioManager::class.java) ?: return
            try {
                @Suppress("DEPRECATION")
                val alreadyMuted = am.isStreamMute(AudioManager.STREAM_MUSIC)
                if (on && !alreadyMuted) {
                    am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
                    speakerMutedByUs = true
                } else if (!on && speakerMutedByUs) {
                    am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                    speakerMutedByUs = false
                }
            } catch (e: Exception) {
                Log.w(TAG, "speaker mute unavailable: ${e.message}")
            }
        }
    }

    /** Called by the service when it is destroyed: releases the projection token and every capture resource. */
    fun releaseProjection() {
        val mp: MediaProjection?
        val cb: MediaProjection.Callback?
        synchronized(lock) {
            cb = projectionCallback
            stopInternalLocked()
            mp = projection
            projection = null
        }
        if (cb != null && mp != null) try { mp.unregisterCallback(cb) } catch (_: Exception) {}
        if (mp != null) try { mp.stop() } catch (_: Exception) {}
    }

    override fun requestKeyFrame() {
        val h = encoderHandler
        val e = encoder
        if (h != null && e != null) h.post {
            if (e === encoder) try { e.setParameters(android.os.Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }) } catch (_: Exception) {}
        }
    }

    override fun setBitrate(kbps: Int) {
        val h = encoderHandler
        val e = encoder
        val value = kbps.coerceIn(100, 500_000)
        if (h != null && e != null) h.post {
            if (e === encoder) try {
                e.setParameters(android.os.Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, value * 1000) })
                synchronized(lock) { format = format?.copy(bitrateKbps = value) }
            } catch (ex: Exception) { Log.w(TAG, "bitrate: ${ex.message}") }
        }
    }

    override fun setFps(fps: Int) {
        val value = fps.coerceIn(10, 240)
        val changed = synchronized(lock) {
            val req = request ?: return
            val next = req.copy(fps = value)
            if (next == req) return
            request = next
            true
        }
        if (changed) main.post {
            synchronized(lock) {
                if (running) rebuild(sourceW, sourceH)
            }
        }
    }

    override fun typeText(text: String) {
        if (!controlEnabled()) return
        if (ShellControl.available.value) {
            // Pasting works in every text field, also for characters that no key has.
            setClipboardText(text)
            main.postDelayed({ if (controlEnabled()) direct.tap(KeyEvent.KEYCODE_PASTE) }, 80)
            return
        }
        (LumioAccessibilityService.current as? LumioAccessibilityService)?.typeIntoFocusedField(text)
    }

    override fun power(action: String) {
        if (action == "lock") input?.system(SystemAction.LOCK)
    }

    override fun setClipboardText(text: String) {
        main.post {
            try {
                context.getSystemService(ClipboardManager::class.java)?.setPrimaryClip(ClipData.newPlainText("流光", text))
            } catch (e: Exception) { Log.w(TAG, "clipboard: ${e.message}") }
        }
    }

    override fun setClipboardImage(png: ByteArray) {
        main.post {
            try {
                val bitmap = BitmapFactory.decodeByteArray(png, 0, png.size) ?: return@post
                val values = ContentValues().apply {
                    put(MediaStore.Images.Media.DISPLAY_NAME, "lumio-${System.currentTimeMillis()}.png")
                    put(MediaStore.Images.Media.MIME_TYPE, "image/png")
                    put(MediaStore.Images.Media.RELATIVE_PATH, "Pictures/Lumio")
                    put(MediaStore.Images.Media.IS_PENDING, 1)
                }
                val uri = context.contentResolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values) ?: return@post
                context.contentResolver.openOutputStream(uri)?.use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }
                values.clear(); values.put(MediaStore.Images.Media.IS_PENDING, 0)
                context.contentResolver.update(uri, values, null, null)
                context.getSystemService(ClipboardManager::class.java)?.setPrimaryClip(ClipData.newUri(context.contentResolver, "流光图片", uri))
            } catch (e: Exception) { Log.w(TAG, "clipboard image: ${e.message}") }
        }
    }

    /** Captures media/game playback audio (never microphone input). */
    private inner class AudioCapture(mp: MediaProjection, private val out: HostOutput) {
        private val record: AudioRecord
        private val thread: Thread
        private val opus = OpusPacketEncoder()
        @Volatile private var active = true

        init {
            if (ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                throw SecurityException("RECORD_AUDIO permission is required for playback capture")
            }
            val config = AudioPlaybackCaptureConfiguration.Builder(mp)
                .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                .addMatchingUsage(AudioAttributes.USAGE_GAME)
                .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                .build()
            val fmt = AudioFormat.Builder()
                .setSampleRate(48000)
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                .build()
            val min = AudioRecord.getMinBufferSize(48000, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT)
            record = AudioRecord.Builder()
                .setAudioFormat(fmt)
                .setBufferSizeInBytes(max(min, 960 * 2 * 4))
                .setAudioPlaybackCaptureConfig(config)
                .build()
            if (record.state != AudioRecord.STATE_INITIALIZED) {
                record.release()
                throw IllegalStateException("AudioRecord is not initialized")
            }
            thread = Thread({ loop() }, "lumio-audio-capture").apply { isDaemon = true }
        }

        fun start() {
            record.startRecording()
            if (record.recordingState != AudioRecord.RECORDSTATE_RECORDING) {
                record.release()
                throw IllegalStateException("AudioRecord did not start")
            }
            thread.start()
        }

        private fun loop() {
            val pcm = ShortArray(960 * 2 * 2)
            val packet = ByteArray(2048)
            try {
                while (active) {
                    val n = record.read(pcm, 0, pcm.size)
                    if (n <= 0) {
                        if (!active) break
                        continue
                    }
                    var off = 0
                    while (off + 960 <= n && active) {
                        val len = try { opus.encode(pcm, off, packet, 0) } catch (_: Exception) { -1 }
                        if (len > 0) {
                            try { out.onAudio(packet.copyOf(len), len, nowUs()) } catch (e: Exception) { Log.w(TAG, "audio out: ${e.message}") }
                        }
                        off += 960
                    }
                }
            } catch (e: Exception) {
                if (active) Log.w(TAG, "audio read: ${e.message}")
            }
        }

        fun stop() {
            active = false
            try { record.stop() } catch (_: Exception) {}
            try { thread.join(800) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
            try { record.release() } catch (_: Exception) {}
        }
    }

    companion object { private const val TAG = "LumioCapture" }
}
