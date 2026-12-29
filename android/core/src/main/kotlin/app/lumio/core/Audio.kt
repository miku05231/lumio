package app.lumio.core

import io.github.jaredmdobson.concentus.OpusApplication
import io.github.jaredmdobson.concentus.OpusDecoder
import io.github.jaredmdobson.concentus.OpusEncoder
import io.github.jaredmdobson.concentus.OpusException
import io.github.jaredmdobson.concentus.OpusSignal

const val AUDIO_RATE = 48_000
const val AUDIO_CHANNELS = 2
const val AUDIO_FRAME = 480 // samples per channel in 10 ms

/** 10 ms stereo Opus packets with in-band FEC. Not thread safe. */
class OpusPacketEncoder(bitrate: Int = 128_000) {
    private val encoder = OpusEncoder(AUDIO_RATE, AUDIO_CHANNELS, OpusApplication.OPUS_APPLICATION_AUDIO).apply {
        this.bitrate = bitrate
        useInbandFEC = true
        packetLossPercent = 5
        complexity = 5
        signalType = OpusSignal.OPUS_SIGNAL_AUTO
    }

    /** Encodes [AUDIO_FRAME] interleaved stereo samples and returns the packet size. */
    fun encode(pcm: ShortArray, offset: Int, out: ByteArray, outOffset: Int): Int =
        encoder.encode(pcm, offset, AUDIO_FRAME, out, outOffset, out.size - outOffset)
}

/**
 * Orders audio packets and decides how much to hold back. The delay starts at 30 ms and moves between
 * 20 and 120 ms with the measured jitter: up at once, down slowly.
 */
class JitterBuffer {
    enum class Take { PACKET, LOST, EMPTY }

    private val slots = Array(SLOTS) { ByteArray(1500) }
    private val lengths = IntArray(SLOTS)
    private val sequence = LongArray(SLOTS) { -1 }
    private var highest = -1L
    private var next = -1L
    private var playing = false
    private var transitBase = Double.NaN
    private var jitterPeakMs = 0.0

    var targetMs = 30.0
        private set
    var lost = 0L; private set
    var late = 0L; private set
    var underruns = 0L; private set

    val bufferedMs: Double
        @Synchronized get() = if (next < 0) 0.0 else (highest - next + 1).coerceAtLeast(0) * 10.0

    @Synchronized
    fun put(seq: Int, data: ByteArray, offset: Int, length: Int, nowUs: Long) {
        if (length !in 1..1500) return
        val s = seq.toLong() and 0xFFFFFFFFL
        val again = measure(s, nowUs)
        if (next < 0 || again) next = s
        if (again) playing = false
        if (s < next) { late++; return }
        if (s - next >= SLOTS) {
            // The player fell far behind or the stream jumped: start again at the new position.
            next = s
            playing = false
        }
        val slot = (s % SLOTS).toInt()
        System.arraycopy(data, offset, slots[slot], 0, length)
        lengths[slot] = length
        sequence[slot] = s
        if (s > highest) highest = s
    }

    /** True after a pause: sound that was switched off keeps its numbers, so its clock starts anew. */
    private fun measure(seq: Long, nowUs: Long): Boolean {
        // Transit = arrival minus nominal send time. Its distance from the lowest seen value is the jitter.
        val transit = nowUs / 1000.0 - seq * 10.0
        if (transitBase.isNaN() || transit < transitBase) transitBase = transit
        else transitBase += 0.002 // follows a drifting clock
        val jitter = transit - transitBase
        if (jitter > 1000) {
            transitBase = transit
            jitterPeakMs = 0.0
            targetMs = 30.0
            return true
        }
        jitterPeakMs = if (jitter > jitterPeakMs) jitter else jitterPeakMs + (jitter - jitterPeakMs) * 0.002
        targetMs = (jitterPeakMs + 15.0).coerceIn(20.0, 120.0).let { if (it > targetMs) it else targetMs + (it - targetMs) * 0.01 }
        return false
    }

    /** Copies the next packet to [out]. LOST: conceal one packet. EMPTY: nothing to play, fade to silence. */
    @Synchronized
    fun take(out: ByteArray): Pair<Take, Int> {
        if (next < 0) return NOTHING
        val held = highest - next + 1
        if (!playing) {
            if (held * 10.0 < targetMs) return NOTHING
            playing = true
        }
        if (held <= 0) {
            playing = false
            underruns++
            jitterPeakMs = (jitterPeakMs + 10).coerceAtMost(105.0)
            return NOTHING
        }
        val slot = (next % SLOTS).toInt()
        if (sequence[slot] != next) {
            next++
            lost++
            return MISSING
        }
        System.arraycopy(slots[slot], 0, out, 0, lengths[slot])
        next++
        return Take.PACKET to lengths[slot]
    }

    /** The packet after a lost one carries a coarse copy of it. Returns its size, or 0. */
    @Synchronized
    fun peekForFec(out: ByteArray): Int {
        val slot = (next.coerceAtLeast(0) % SLOTS).toInt()
        if (sequence[slot] != next) return 0
        System.arraycopy(slots[slot], 0, out, 0, lengths[slot])
        return lengths[slot]
    }

    private companion object {
        const val SLOTS = 64
        val NOTHING = Take.EMPTY to 0
        val MISSING = Take.LOST to 0
    }
}

/**
 * From packets to a continuous PCM stream: jitter buffer, Opus with FEC and concealment, and a very small
 * change of speed (up to 0.8 %) that keeps the delay at its target and absorbs clock drift.
 */
class AudioReceiver {
    val jitter = JitterBuffer()
    private val decoder = OpusDecoder(AUDIO_RATE, AUDIO_CHANNELS)
    private val packet = ByteArray(1500)
    private val pcm = ShortArray(MAX_DECODE * 2)
    private var pcmFrames = 0
    private var concealed = 0
    private var primed = false

    // Resampler: the last three input frames and a fractional position.
    private val history = ShortArray(6)
    private var position = 0.0

    @Volatile var muted = false
    @Volatile var volume = 1f
    private var gain = 1f

    /** Called once, with the first sound that arrives. */
    @Volatile var onFirst: (() -> Unit)? = null

    fun onPayload(payload: ByteArray, length: Int, seq: Int, nowUs: Long) {
        if (length <= 4) return
        jitter.put(seq, payload, 4, length - 4, nowUs)
        onFirst?.let { onFirst = null; it() }
    }

    /**
     * Fills [out] with about 10 ms and returns the number of frames, always at least one packet's worth of
     * time so that a blocking writer paces the loop. [deviceMs] is what the output device still holds.
     */
    fun next(out: ShortArray, deviceMs: Double): Int {
        decodeOne()
        val error = jitter.bufferedMs - jitter.targetMs
        val ratio = 1.0 + when {
            !primed -> 0.0
            error > 60 -> 0.03
            error > 12 -> 0.008
            error < -12 && deviceMs < 40 -> -0.005
            else -> 0.0
        }
        val frames = resample(out, ratio)
        val wanted = if (muted) 0f else volume
        for (i in 0 until frames) {
            gain += (wanted - gain) * 0.005f
            out[i * 2] = (out[i * 2] * gain).toInt().toShort()
            out[i * 2 + 1] = (out[i * 2 + 1] * gain).toInt().toShort()
        }
        return frames
    }

    private fun decodeOne() {
        val (kind, length) = jitter.take(packet)
        try {
            pcmFrames = when (kind) {
                JitterBuffer.Take.PACKET -> {
                    primed = true
                    concealed = 0
                    decoder.decode(packet, 0, length, pcm, 0, MAX_DECODE, false)
                }
                JitterBuffer.Take.LOST -> {
                    val ahead = jitter.peekForFec(packet)
                    if (ahead > 0) decoder.decode(packet, 0, ahead, pcm, 0, AUDIO_FRAME, true)
                    else decoder.decode(null, 0, 0, pcm, 0, AUDIO_FRAME, false)
                }
                JitterBuffer.Take.EMPTY ->
                    // Opus fades its concealment out by itself; after 50 ms plain silence is cheaper.
                    if (primed && concealed++ < 5) decoder.decode(null, 0, 0, pcm, 0, AUDIO_FRAME, false) else silence()
            }
        } catch (e: OpusException) {
            Log.w("Audio", "undecodable packet", e)
            pcmFrames = silence()
        }
        if (pcmFrames <= 0) pcmFrames = silence()
    }

    private fun silence(): Int {
        java.util.Arrays.fill(pcm, 0, AUDIO_FRAME * 2, 0)
        return AUDIO_FRAME
    }

    /** Cubic (Hermite) interpolation over the input; a ratio above 1 plays faster. */
    private fun resample(out: ShortArray, ratio: Double): Int {
        var n = 0
        val limit = out.size / 2
        while (position < pcmFrames && n < limit) {
            val i = position.toInt()
            val t = (position - i).toFloat()
            for (c in 0..1) {
                val a = sample(i - 3, c)
                val b = sample(i - 2, c)
                val d = sample(i - 1, c)
                val e = sample(i, c)
                val c1 = 0.5f * (d - a)
                val c2 = a - 2.5f * b + 2f * d - 0.5f * e
                val c3 = 0.5f * (e - a) + 1.5f * (b - d)
                val v = ((c3 * t + c2) * t + c1) * t + b
                out[n * 2 + c] = v.coerceIn(-32768f, 32767f).toInt().toShort()
            }
            n++
            position += ratio
        }
        position -= pcmFrames
        for (k in 0..2) for (c in 0..1) history[k * 2 + c] = pcm[(pcmFrames - 3 + k) * 2 + c]
        return n
    }

    private fun sample(i: Int, c: Int): Float = if (i >= 0) pcm[i * 2 + c].toFloat() else history[(i + 3) * 2 + c].toFloat()

    companion object {
        const val MAX_DECODE = 5760
        /** Room that [next] needs: the longest legal packet and the slowest speed. */
        const val MAX_OUT = MAX_DECODE * 2 + 256
    }
}
