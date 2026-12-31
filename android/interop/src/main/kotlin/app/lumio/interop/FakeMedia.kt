package app.lumio.interop

import app.lumio.core.*
import java.io.File
import java.io.OutputStream
import java.util.Random
import java.util.concurrent.CopyOnWriteArrayList
import java.util.zip.CRC32
import kotlin.math.PI
import kotlin.math.sin
import kotlin.math.sqrt

/*
 * A fake frame that both ends can check:
 *   "LFK1", u32 counter, u32 reference (counter of the frame it builds on, its own for a key frame), u32 crc32 of the rest, noise.
 * Everything else, such as a real Annex B stream, is counted and may be written to a file.
 */
const val FAKE_MAGIC = 0x4C464B31

private fun ByteArray.put(at: Int, v: Int) { for (i in 0..3) this[at + i] = (v ushr (24 - 8 * i)).toByte() }
private fun ByteArray.get32(at: Int): Int { var v = 0; for (i in 0..3) v = (v shl 8) or (this[at + i].toInt() and 255); return v }
private fun crc(d: ByteArray, from: Int, to: Int): Int = CRC32().apply { update(d, from, to - from) }.value.toInt()

/** Screen of a pretended host. [annexB]: sends the frames of an H.264 file in a loop instead of noise. */
class FakeSource(private val annexB: File? = null, private val control: Boolean = true, private val width: Int = 1920, private val height: Int = 1080) : HostSource {
    val events = CopyOnWriteArrayList<String>()
    val texts = CopyOnWriteArrayList<String>()
    @Volatile var clipboard: String? = null
    @Volatile var image: ByteArray? = null
    @Volatile private var run: Run? = null
    @Volatile var bitrateKbps = 8000
    @Volatile var speakerMuted = false
        private set
    @Volatile private var rate = 60
    @Volatile private var keyWanted = true
    @Volatile var keyFrames = 0

    override fun caps() = RemoteCaps(input = control, touch = control, pad = true, clipboard = true, files = true, power = true, audio = true)
    override fun displays() = listOf(DisplayInfo("1", "测试屏幕", width, height, 60, primary = true, virtual = false))
    override val sendsAudio = true

    private inner class Run(val output: HostOutput, val format: VideoFormat) {
        @Volatile var stop = false
        val video = Thread({ videoLoop() }, "fake-video").apply { start() }
        val audio = Thread({ audioLoop() }, "fake-audio").apply { start() }

        private fun videoLoop() {
            val random = Random(1)
            val units = annexB?.let(::accessUnits)
            var n = 0
            var next = System.nanoTime()
            var frame = ByteArray(0)
            while (!stop) {
                next += 1_000_000_000L / rate
                val wait = next - System.nanoTime()
                if (wait > 0) Thread.sleep(wait / 1_000_000, (wait % 1_000_000).toInt()) else next = System.nanoTime()
                val captured = nowUs()
                if (units != null) {
                    val unit = units[n % units.size]
                    output.onVideo(unit.first, unit.first.size, unit.second, captured)
                    if (unit.second) keyFrames++
                    n++
                    continue
                }
                val key = keyWanted
                keyWanted = false
                val mean = bitrateKbps * 125 / rate
                val size = (if (key) mean * 5 else mean / 2 + random.nextInt(mean)).coerceAtLeast(17)
                if (frame.size < size) frame = ByteArray(size * 2)
                for (i in 16 until size step 7) frame[i] = random.nextInt().toByte()
                frame.put(0, FAKE_MAGIC)
                frame.put(4, n)
                frame.put(8, if (key) n else n - 1)
                frame.put(12, crc(frame, 16, size))
                if (key) keyFrames++
                output.onVideo(frame, size, key, captured)
                n++
            }
        }

        private fun audioLoop() {
            val encoder = OpusPacketEncoder()
            val pcm = ShortArray(AUDIO_FRAME * 2)
            val opus = ByteArray(1500)
            var phase = 0.0
            var next = System.nanoTime()
            while (!stop) {
                next += 10_000_000
                val wait = next - System.nanoTime()
                if (wait > 0) Thread.sleep(wait / 1_000_000, (wait % 1_000_000).toInt())
                for (i in 0 until AUDIO_FRAME) {
                    val v = (sin(phase) * 9000).toInt().toShort()
                    phase += 2 * PI * 440 / AUDIO_RATE
                    pcm[i * 2] = v
                    pcm[i * 2 + 1] = v
                }
                output.onAudio(opus, encoder.encode(pcm, 0, opus, 0), nowUs())
            }
        }
    }

    override fun start(request: StreamRequest, viewerName: String, output: HostOutput): VideoFormat {
        val codec = if (annexB != null) VideoCodec.H264 else request.codecs.first()
        rate = request.fps
        val format = VideoFormat(codec, width, height, rate, bitrateKbps)
        keyWanted = true
        run = Run(output, format)
        return format
    }

    /** Milliseconds of every rest, and what the app does when the capture is over. */
    val rests = CopyOnWriteArrayList<Long>()
    @Volatile var onStopped: () -> Unit = {}

    @Volatile var expired = false
    override fun restExpired() = expired
    override fun rest(ms: Long) { rests += ms; end() }
    override fun stop() { end(); onStopped() }

    private fun end() {
        val r = run ?: return
        run = null
        r.stop = true
        r.video.join(2000)
        r.audio.join(2000)
    }

    /** Pretends that the screen was turned. */
    fun rotate() {
        val r = run ?: return
        keyWanted = true
        r.output.onFormat(VideoFormat(r.format.codec, height, width, rate, bitrateKbps))
    }

    override fun requestKeyFrame() { keyWanted = true }
    override fun setBitrate(kbps: Int) { bitrateKbps = kbps }
    override fun setFps(fps: Int) { rate = fps }
    override fun setSpeakerMuted(on: Boolean) { speakerMuted = on }
    override fun typeText(text: String) { texts += text }
    override fun power(action: String) { events += "power $action" }
    override fun setClipboardText(text: String) { clipboard = text }
    override fun setClipboardImage(png: ByteArray) { image = png }

    override val input: InputTarget? = if (!control) null else object : InputTarget {
        override fun pointerAbsolute(x: Int, y: Int) { events += "move $x $y" }
        override fun pointerRelative(dx: Int, dy: Int) { events += "relative $dx $dy" }
        override fun button(button: Int, down: Boolean, x: Int, y: Int) { events += "button $button $down $x $y" }
        override fun wheel(vertical: Int, horizontal: Int) { events += "wheel $vertical $horizontal" }
        override fun key(virtualKey: Int, scanCode: Int, down: Boolean) { events += "key $virtualKey $scanCode $down" }
        override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) { events += "touch $pointer $phase $x $y" }
        override fun gamepad(pad: Int, state: PadState) { events += "pad $pad ${state.buttons} ${state.lx}" }
        override fun system(action: Int) { events += "system $action" }
        override fun releaseAll() { events += "release" }
    }
}

/** Splits an Annex B H.264 file into access units, true for those with an IDR picture. */
fun accessUnits(file: File): List<Pair<ByteArray, Boolean>> {
    val d = file.readBytes()
    val starts = ArrayList<Int>()
    var i = 0
    while (i + 3 < d.size) {
        if (d[i].toInt() == 0 && d[i + 1].toInt() == 0 && d[i + 2].toInt() == 1) { starts += if (i > 0 && d[i - 1].toInt() == 0) i - 1 else i; i += 3 } else i++
    }
    val out = ArrayList<Pair<ByteArray, Boolean>>()
    var from = -1
    var picture = false
    var key = false
    for ((n, s) in starts.withIndex()) {
        val header = d[s + if (d[s + 2].toInt() == 1) 3 else 4].toInt() and 31
        val first = header in 1..5 && (d[s + if (d[s + 2].toInt() == 1) 4 else 5].toInt() and 0x80) != 0
        if (from < 0) from = s
        else if (picture && (header in 6..9 || first)) { out += d.copyOfRange(from, s) to key; from = s; picture = false; key = false }
        if (header in 1..5) picture = true
        if (header == 5) key = true
        if (n == starts.size - 1 && picture) out += d.copyOfRange(from, d.size) to key
    }
    require(out.isNotEmpty() && out[0].second) { "no H.264 stream that begins with a key frame" }
    return out
}

/** Checks fake frames, counts the others. */
class CheckingSink(private val dump: OutputStream? = null) : VideoSink {
    override var onKeyFrameNeeded: () -> Unit = {}
    @Volatile var frames = 0
    @Volatile var fake = 0
    @Volatile var keyFrames = 0
    @Volatile var bytes = 0L
    @Volatile var hostUs = 0L
    val errors = CopyOnWriteArrayList<String>()
    val formats = CopyOnWriteArrayList<VideoFormat>()
    private var last = -1
    private var lastIndex = -1
    private var second = System.nanoTime()
    private var counted = 0
    @Volatile private var rate = 0.0

    override fun configure(format: VideoFormat) { formats += format }

    override fun onFrame(frame: CompletedFrame) {
        frames++
        bytes += frame.size
        hostUs += frame.hostUs
        if (frame.keyFrame) keyFrames++
        // After a reconnect the numbers start again with a key frame.
        if (frame.index <= lastIndex && !frame.keyFrame) errors += "frame ${frame.index} after $lastIndex"
        lastIndex = frame.index
        dump?.write(frame.data, 0, frame.size)
        if (frame.size < 17 || frame.data.get32(0) != FAKE_MAGIC) return
        fake++
        val n = frame.data.get32(4)
        val reference = frame.data.get32(8)
        if (crc(frame.data, 16, frame.size) != frame.data.get32(12)) errors += "frame $n is damaged"
        if (frame.keyFrame != (n == reference)) errors += "frame $n has a wrong key flag"
        if (!frame.keyFrame && reference != last) errors += "frame $n builds on $reference, but $last was shown"
        last = n
    }

    override fun stats(): DecoderStats {
        val now = System.nanoTime()
        rate = (frames - counted) / ((now - second) / 1e9)
        counted = frames
        second = now
        return DecoderStats(1.0, 1.0, rate, 0, "fake")
    }

    override fun stop() { dump?.flush() }
}

/** Plays in real time into a measurement. */
class CheckingAudio : AudioSink {
    @Volatile private var thread: Thread? = null
    @Volatile var frames = 0L
    @Volatile var energy = 0.0
    @Volatile var source: AudioReceiver? = null
    val rms get() = if (frames == 0L) 0.0 else sqrt(energy / frames)
    override val deviceMs = 20.0

    override fun start(source: AudioReceiver) {
        this.source = source
        thread = Thread({
            val out = ShortArray(AudioReceiver.MAX_OUT * 2)
            var due = System.nanoTime()
            try {
                while (thread === Thread.currentThread()) {
                    val n = source.next(out, deviceMs)
                    for (i in 0 until n) { val v = out[i * 2].toDouble(); energy += v * v }
                    frames += n
                    due += n * 1_000_000_000L / AUDIO_RATE
                    val wait = due - System.nanoTime()
                    if (wait > 0) Thread.sleep(wait / 1_000_000, (wait % 1_000_000).toInt())
                }
            } catch (_: InterruptedException) {
                // stop() was called
            }
        }, "fake-audio-out").apply { isDaemon = true; start() }
    }

    override fun stop() { val t = thread; thread = null; t?.interrupt() }
}
