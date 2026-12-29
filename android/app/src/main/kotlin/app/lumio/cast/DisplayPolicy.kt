package app.lumio.cast

import kotlin.math.floor

/**
 * Pure display negotiation rules shared by the runtime and the live session controls.
 * The host receives an orientation-independent fit request; zero means "use the host's own size".
 */
object DisplayPolicy {
    const val MIN_FPS = 10
    const val MAX_FPS = 240

    /** Whole frames per second the panel can actually present. Never rounds up past its refresh. */
    fun panelFps(refreshHz: Float?, fallback: Int = 60): Int {
        val hz = refreshHz?.takeIf { it.isFinite() && it > 0f } ?: fallback.toFloat()
        return floor(hz.toDouble()).toInt().coerceIn(MIN_FPS, MAX_FPS)
    }

    /** Requested stream rate: the user's ceiling, the protocol range and the local panel ceiling. */
    fun frameRate(panelHz: Float?, requestedFps: Int): Int {
        val asked = requestedFps.coerceIn(MIN_FPS, MAX_FPS)
        return minOf(asked, panelFps(panelHz, asked))
    }

    /**
     * -1 follows the other screen's native size (zero request dimensions).
     * 0 follows this screen. A positive value caps the longest side at that many pixels.
     */
    fun requestSize(ownWidth: Int, ownHeight: Int, resolution: Int): Pair<Int, Int> {
        val w = ownWidth.coerceAtLeast(160)
        val h = ownHeight.coerceAtLeast(160)
        if (resolution < 0) return 0 to 0
        val maxSide = if (resolution > 0) minOf(resolution, maxOf(w, h)) else maxOf(w, h)
        val scale = maxSide.toFloat() / maxOf(w, h)
        return (w * scale).toInt().coerceAtLeast(160) to (h * scale).toInt().coerceAtLeast(160)
    }
}
