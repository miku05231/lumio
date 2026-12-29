package app.lumio.cast.service

/** What the owner of the phone allows, whatever a viewer asks for. 0 leaves the choice to the viewer. */
data class CastLimits(val audio: Boolean = true, val maxFps: Int = 0, val maxShortEdge: Int = 0) {
    fun fps(wanted: Int, panel: Int): Int = minOf(wanted, panel, if (maxFps > 0) maxFps else Int.MAX_VALUE).coerceIn(10, 240)

    /** Factor from the screen to the picture, never above 1. A viewer that asks for 0 x 0 wants the size of the screen. */
    fun scale(width: Int, height: Int, screenWidth: Int, screenHeight: Int): Float {
        val long = maxOf(width, height)
        val wanted = if (long > 0) long.coerceIn(160, 4096) / maxOf(screenWidth, screenHeight).toFloat() else 1f
        val allowed = if (maxShortEdge > 0) maxShortEdge / minOf(screenWidth, screenHeight).toFloat() else 1f
        return minOf(1f, wanted, allowed, 4096f / maxOf(screenWidth, screenHeight))
    }
}
