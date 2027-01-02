package app.lumio.cast.media

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Process
import android.view.Surface
import app.lumio.core.CompletedFrame
import app.lumio.core.DecoderStats
import app.lumio.core.FramePacer
import app.lumio.core.Log
import app.lumio.core.ParameterSets
import app.lumio.core.VideoCodec
import app.lumio.core.VideoFormat
import app.lumio.core.VideoSink
import java.nio.ByteBuffer
import java.util.ArrayDeque

/**
 * Hardware decoding straight to a surface. Frames go into the codec on the network thread when a buffer is
 * free, and come out on the codec's own thread; nothing waits in a queue in between. When the phone cannot
 * keep up, the backlog is dropped and a key frame is requested, instead of the delay growing.
 * [onPicture] says false when a stream begins that needs a new codec, and true once a picture of it is really on the screen. Both are said under the
 * lock, so they come in the order in which they are true. A fast phone shows the first picture before anybody has heard of the new state of the session.
 */
class VideoDecoder(private val onPicture: (Boolean) -> Unit, private val onUnsupported: (VideoCodec) -> Unit) : VideoSink {
    private class Pending(var data: ByteArray, var size: Int, var ptsUs: Long, var key: Boolean)

    override var onKeyFrameNeeded: () -> Unit = {}

    /** Presents frames at even distances for the price of a few milliseconds. */
    @Volatile var smooth = false

    private val lock = Any()
    private val thread = HandlerThread("lumio-decoder", Process.THREAD_PRIORITY_URGENT_DISPLAY).apply { start() }
    private val handler = Handler(thread.looper)
    private var surface: Surface? = null
    private var format: VideoFormat? = null
    private var codec: MediaCodec? = null
    private var generation = 0
    private val freeInputs = ArrayDeque<Int>()
    private val waiting = ArrayDeque<Pending>()
    private val pool = ArrayDeque<Pending>()
    private var needKey = true
    private var failures = 0
    private var name = ""
    private val pacer = FramePacer()

    // Capture times are 32 bits on the wire and grow without a wrap here.
    private var lastCapture = 0
    private var captureUs = 0L
    private var lastPts = -1L

    private val queuedAt = LongArray(RING)
    private val queuedPts = LongArray(RING) { -1 }
    private var ringAt = 0
    private var decodeNs = 0L
    private var decoded = 0
    private var renderNs = 0L
    private var rendered = 0
    private var shown = 0
    private var statsAt = System.nanoTime()
    private val outputAt = LongArray(RING)
    private var pictureReported = false
    private var pictureDue = false

    fun setSurface(value: Surface?) {
        synchronized(lock) {
            if (surface === value) return
            surface = value
            if (value == null) {
                releaseCodec()
                return
            }
            needKey = true
        }
        if (format != null) onKeyFrameNeeded()
    }

    override fun configure(format: VideoFormat) {
        synchronized(lock) {
            val old = this.format
            this.format = format
            pacer.reset(format.fps)
            // Another bitrate or frame rate, or a connection that comes back, keeps the codec: the last picture stays and nothing has to cover it.
            if (needsNewCodec(codec != null, old, format)) {
                // Sizes may change in the stream, but not every decoder survives it. A new one always does.
                releaseCodec()
                onPicture(false)
                needKey = true
                failures = 0
            }
        }
    }

    override fun onFrame(frame: CompletedFrame) {
        var ask = false
        synchronized(lock) {
            if (surface == null || format == null) { needKey = true; return }
            if (needKey && !frame.keyFrame) ask = true
            else {
                if (codec == null && !open(frame)) ask = true
                else if (codec != null) {
                    needKey = false
                    val pts = timestamp(frame.captureUs)
                    pacer.onArrival(pts, System.nanoTime() / 1000)
                    val index = if (waiting.isEmpty()) freeInputs.poll() else null
                    if (index != null) submit(index, frame.data, frame.size, pts, frame.keyFrame)
                    else if (waiting.size >= MAX_WAITING) {
                        waiting.forEach { if (pool.size < MAX_WAITING) pool.push(it) }
                        waiting.clear()
                        needKey = true
                        ask = true
                        Log.w(TAG, "decoder is behind, starting again from a key frame")
                    } else {
                        val p = pool.poll() ?: Pending(ByteArray(0), 0, 0, false)
                        if (p.data.size < frame.size) p.data = ByteArray(frame.size * 3 / 2)
                        System.arraycopy(frame.data, 0, p.data, 0, frame.size)
                        p.size = frame.size
                        p.ptsUs = pts
                        p.key = frame.keyFrame
                        waiting.addLast(p)
                    }
                }
            }
        }
        // Not under the lock: the answer may come back into this object.
        if (ask) handler.post { onKeyFrameNeeded() }
    }

    private fun timestamp(capture: Int): Long {
        captureUs += if (lastPts < 0) 0L else (capture - lastCapture).toLong().coerceAtLeast(0)
        lastCapture = capture
        if (captureUs <= lastPts) captureUs = lastPts + 1
        lastPts = captureUs
        return captureUs
    }

    private fun submit(index: Int, data: ByteArray, size: Int, pts: Long, key: Boolean) {
        val c = codec ?: return
        try {
            val buffer = c.getInputBuffer(index) ?: return
            buffer.clear()
            if (buffer.capacity() < size) {
                Log.e(TAG, "frame of $size bytes does not fit into ${buffer.capacity()}")
                c.queueInputBuffer(index, 0, 0, pts, 0)
                needKey = true
                handler.post { onKeyFrameNeeded() }
                return
            }
            buffer.put(data, 0, size)
            queuedPts[ringAt] = pts
            queuedAt[ringAt] = System.nanoTime()
            ringAt = (ringAt + 1) % RING
            c.queueInputBuffer(index, 0, size, pts, if (key) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0)
        } catch (e: IllegalStateException) {
            fail(e)
        }
    }

    /** Opens the decoder for a key frame, from the fastest settings down to the plain ones. */
    private fun open(frame: CompletedFrame): Boolean {
        val f = format!!
        val target = surface!!
        val candidates = CodecSupport.decoders(f.codec)
        for (info in candidates) for (level in 0..2) {
            var c: MediaCodec? = null
            try {
                c = MediaCodec.createByCodecName(info.name)
                val media = MediaFormat.createVideoFormat(f.codec.mime, f.width, f.height)
                ParameterSets.of(f.codec, frame.data, frame.size).forEachIndexed { i, set -> media.setByteBuffer("csd-$i", ByteBuffer.wrap(set)) }
                media.setInteger(MediaFormat.KEY_FRAME_RATE, f.fps)
                media.setInteger(MediaFormat.KEY_PRIORITY, 0)
                media.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, (f.width * f.height * 3 / 4).coerceIn(512 * 1024, 8 * 1024 * 1024))
                if (level < 2) tune(media, info, c, f, level)
                val mine = ++generation
                c.setCallback(Callback(mine), handler)
                c.setOnFrameRenderedListener({ _, pts, nano -> onRendered(mine, pts, nano) }, handler)
                c.configure(media, target, null, 0)
                c.start()
                codec = c
                name = info.name
                Log.i(TAG, "${info.name}, ${f.codec.label} ${f.width}x${f.height}@${f.fps}, level $level")
                return true
            } catch (e: Exception) {
                Log.w(TAG, "${info.name} refused level $level: ${e.message}")
                c?.release()
            }
        }
        Log.e(TAG, "no decoder for ${f.codec.label}")
        needKey = true
        handler.post { onUnsupported(f.codec) }
        return false
    }

    private fun tune(media: MediaFormat, info: MediaCodecInfo, c: MediaCodec, f: VideoFormat, level: Int) {
        val official = CodecSupport.lowLatency(info, f.codec.mime)
        val supported = if (Build.VERSION.SDK_INT >= 31) {
            try { c.supportedVendorParameters.toSet() } catch (_: Exception) { null }
        } else null
        val plan = DecoderTuning.plan(level, Build.VERSION.SDK_INT, info.name, official, f.fps, supported)
        if (plan.platformLowLatency) media.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        plan.operatingRate?.let { media.setInteger(MediaFormat.KEY_OPERATING_RATE, it) }
        plan.vendorKeys.forEach { media.setInteger(it.first, it.second) }
    }

    private inner class Callback(private val mine: Int) : MediaCodec.Callback() {
        override fun onInputBufferAvailable(c: MediaCodec, index: Int) = synchronized(lock) {
            if (mine != generation) return
            val p = waiting.poll()
            if (p == null) freeInputs.addLast(index)
            else {
                submit(index, p.data, p.size, p.ptsUs, p.key)
                pool.push(p)
            }
            Unit
        }

        override fun onOutputBufferAvailable(c: MediaCodec, index: Int, info: MediaCodec.BufferInfo) = synchronized(lock) {
            if (mine != generation) return
            val now = System.nanoTime()
            for (i in 0 until RING) if (queuedPts[i] == info.presentationTimeUs) {
                decodeNs += now - queuedAt[i]
                decoded++
                outputAt[i] = now
                break
            }
            try {
                if (info.size == 0 && info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) c.releaseOutputBuffer(index, false)
                // Two frames for one refresh: the later one replaces the earlier one in the compositor.
                else {
                    c.releaseOutputBuffer(index, pacer.releaseAtUs(info.presentationTimeUs, now / 1000, smooth) * 1000)
                    // Some decoders report a picture only together with the next one, and a screen where nothing moves has no next one.
                    if (!pictureDue) { pictureDue = true; handler.postDelayed({ pictureUp(mine) }, SHOWN_AT_LATEST_MS) }
                }
                failures = 0
            } catch (e: IllegalStateException) {
                fail(e)
            }
        }

        override fun onError(c: MediaCodec, e: MediaCodec.CodecException) = synchronized(lock) {
            if (mine == generation) fail(e)
        }

        override fun onOutputFormatChanged(c: MediaCodec, format: MediaFormat) = Log.d(TAG, "output $format")
    }

    private fun onRendered(mine: Int, pts: Long, nano: Long) {
        synchronized(lock) {
            if (mine != generation) return
            shown++
            for (i in 0 until RING) if (queuedPts[i] == pts && outputAt[i] != 0L) {
                renderNs += (nano - outputAt[i]).coerceIn(0, 200_000_000)
                rendered++
                break
            }
        }
        pictureUp(mine)
    }

    private fun pictureUp(mine: Int) {
        synchronized(lock) {
            if (mine != generation || pictureReported || !pictureDue) return
            pictureReported = true
            onPicture(true)
        }
    }

    private fun fail(e: Exception) {
        Log.e(TAG, "decoder failed", e)
        releaseCodec()
        needKey = true
        val f = format
        if (++failures >= 3 && f != null) handler.post { onUnsupported(f.codec) } else handler.post { onKeyFrameNeeded() }
    }

    private fun releaseCodec() {
        generation++
        freeInputs.clear()
        waiting.clear()
        pictureReported = false
        pictureDue = false
        lastPts = -1
        val c = codec ?: return
        codec = null
        try {
            c.stop()
        } catch (e: IllegalStateException) {
            Log.d(TAG, "stop: ${e.message}")
        }
        c.release()
    }

    override fun stats(): DecoderStats = synchronized(lock) {
        val now = System.nanoTime()
        val s = DecoderStats(
            if (decoded > 0) decodeNs / 1e6 / decoded else 0.0, if (rendered > 0) renderNs / 1e6 / rendered else 0.0,
            shown * 1e9 / (now - statsAt).coerceAtLeast(1), waiting.size, name,
        )
        decodeNs = 0; decoded = 0; renderNs = 0; rendered = 0; shown = 0
        statsAt = now
        s
    }

    override fun stop() = synchronized(lock) {
        releaseCodec()
        format = null
    }

    fun release() {
        stop()
        thread.quitSafely()
    }

    private companion object {
        const val TAG = "Decoder"
        const val RING = 64
        const val MAX_WAITING = 6
        const val SHOWN_AT_LATEST_MS = 100L
    }
}

/** Without a codec the surface went away in between, and the new one is empty: then the same format begins with an empty stage too. */
internal fun needsNewCodec(running: Boolean, old: VideoFormat?, new: VideoFormat): Boolean =
    !running || old?.codec != new.codec || old.width != new.width || old.height != new.height
