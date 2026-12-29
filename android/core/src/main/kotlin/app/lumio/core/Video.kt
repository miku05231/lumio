package app.lumio.core

/** Parameter sets of an Annex B key frame in the form MediaCodec wants them: H.264 as SPS and PPS, HEVC as one block. */
object ParameterSets {
    private const val H264_SPS = 7
    private const val H264_PPS = 8

    fun of(codec: VideoCodec, data: ByteArray, size: Int): List<ByteArray> {
        if (codec == VideoCodec.AV1) return emptyList() // The sequence header is part of every key frame.
        val sps = ArrayList<ByteArray>()
        val pps = ArrayList<ByteArray>()
        forEachUnit(data, size) { start, header, end ->
            val unit = { data.copyOfRange(start, end) }
            if (codec == VideoCodec.H264) when (data[header].toInt() and 31) {
                H264_SPS -> sps += unit()
                H264_PPS -> pps += unit()
            } else if ((data[header].toInt() shr 1 and 63) in 32..34) sps += unit()
        }
        return when {
            sps.isEmpty() -> emptyList()
            codec == VideoCodec.H264 -> listOf(join(sps), join(pps)).filter { it.isNotEmpty() }
            else -> listOf(join(sps))
        }
    }

    private fun join(parts: List<ByteArray>): ByteArray = parts.fold(ByteArray(0)) { a, b -> a + b }

    /** Calls [action] with the start code, the header byte and the end of every NAL unit up to the first picture. */
    private inline fun forEachUnit(data: ByteArray, size: Int, action: (Int, Int, Int) -> Unit) {
        var start = -1
        var header = 0
        var i = 0
        // Parameter sets stand at the front; scanning a whole picture for them would be a waste.
        val limit = minOf(size, 4096)
        while (i + 3 <= limit) {
            if (data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1) {
                val at = if (i > 0 && data[i - 1].toInt() == 0) i - 1 else i
                if (start >= 0) action(start, header, at)
                start = at
                header = i + 3
                i += 3
            } else i++
        }
        if (start in 0 until limit && header < size && size <= 4096) action(start, header, size)
    }
}

/**
 * Maps capture times to times on this device. The offset is the smallest one seen lately, so it follows the
 * clocks but not the jitter. A frame is due at its capture time plus offset plus a small cushion.
 */
class FramePacer {
    private var offset = Long.MAX_VALUE
    private var frameUs = 16_667L
    private var cushionUs = 0.0
    private var lastReleaseUs = 0L

    @Synchronized
    fun reset(fps: Int) {
        offset = Long.MAX_VALUE
        cushionUs = 0.0
        lastReleaseUs = 0
        frameUs = 1_000_000L / fps.coerceAtLeast(1)
    }

    @Synchronized
    fun onArrival(captureUs: Long, nowUs: Long) {
        val seen = nowUs - captureUs
        offset = if (offset == Long.MAX_VALUE || seen < offset) seen else offset + 2 // about 0.1 ms per second upwards
        val late = (seen - offset).coerceIn(0, frameUs).toDouble()
        cushionUs = if (late > cushionUs) cushionUs + (late - cushionUs) * 0.2 else cushionUs + (late - cushionUs) * 0.01
    }

    /** When to show a decoded frame, never in the past and never more than one frame time ahead. */
    @Synchronized
    fun releaseAtUs(captureUs: Long, nowUs: Long, smooth: Boolean): Long {
        if (!smooth || offset == Long.MAX_VALUE) return nowUs
        val due = captureUs + offset + cushionUs.toLong() + DECODE_US
        val at = due.coerceIn(nowUs, nowUs + frameUs)
        // Order is kept even when the clock estimate moves.
        lastReleaseUs = maxOf(at, lastReleaseUs + 1)
        return lastReleaseUs.coerceAtMost(nowUs + frameUs)
    }

    private companion object { const val DECODE_US = 4_000L }
}
