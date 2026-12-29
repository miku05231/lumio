package app.lumio.core

/** Bitrate and FEC share from the viewer's statistics (PROTOCOL 5). One call per second. */
class RateController(maxKbps: Int, var automatic: Boolean = true) {
    data class Report(
        val framesOk: Long, val framesLost: Long, val shardsLost: Long, val shardsTotal: Long,
        val queueMs: Double, val decodeMs: Double, val rttMs: Double,
    )

    var maxKbps = maxKbps
        set(value) {
            field = value.coerceAtLeast(FLOOR)
            if (!automatic || kbps > field) kbps = field
        }
    var kbps = maxKbps
        private set
    var fecPercent = 10
        private set
    private var clean = 0
    private var lastQueueMs = 0.0
    private var queueGrowth = 0

    fun onReport(r: Report) {
        val shardLoss = if (r.shardsTotal > 0) r.shardsLost.toDouble() / r.shardsTotal else 0.0
        val wanted = (shardLoss * 300 + 5).toInt().coerceIn(5, 40)
        // Protection rises at once and falls slowly, because Wi-Fi losses come in groups.
        fecPercent = if (wanted > fecPercent) wanted else maxOf(wanted, fecPercent - 1)
        if (!automatic) {
            kbps = maxKbps
            return
        }
        val frames = r.framesOk + r.framesLost
        val frameLoss = if (frames > 0) r.framesLost.toDouble() / frames else 0.0
        queueGrowth = if (r.queueMs > lastQueueMs + 4 && r.queueMs > 12) queueGrowth + 1 else 0
        lastQueueMs = r.queueMs
        when {
            frameLoss > 0.05 || queueGrowth >= 2 -> {
                kbps = (kbps * 4 / 5).coerceAtLeast(FLOOR)
                clean = 0
                queueGrowth = 0
            }
            frameLoss > 0 -> clean = 0
            ++clean >= 5 -> {
                kbps = (kbps * 21L / 20).toInt().coerceAtMost(maxKbps)
                clean = 0
            }
        }
    }

    /** What the encoder may use: protection and sound live inside the limit, not on top of it. */
    fun encoderKbps(audio: Boolean): Int =
        ((kbps - if (audio) 160 else 0) * 100L / (100 + fecPercent)).toInt().coerceAtLeast(1_000)

    private companion object { const val FLOOR = 2_000 }
}
