package app.lumio.cast.session

/**
 * Where the remote picture lies in the view, with the local zoom applied. Pure arithmetic, all in view pixels.
 * [insetLeft] and friends keep a fitted picture out of the display cut-out; a filled one ignores them.
 */
data class Viewport(
    val viewWidth: Float = 0f, val viewHeight: Float = 0f,
    val videoWidth: Int = 16, val videoHeight: Int = 9,
    val fill: Boolean = false,
    val zoom: Float = 1f, val panX: Float = 0f, val panY: Float = 0f,
    val insetLeft: Float = 0f, val insetTop: Float = 0f, val insetRight: Float = 0f, val insetBottom: Float = 0f,
) {
    private val areaWidth get() = if (fill) viewWidth else (viewWidth - insetLeft - insetRight)
    private val areaHeight get() = if (fill) viewHeight else (viewHeight - insetTop - insetBottom)
    private val centerX get() = if (fill) viewWidth / 2 else insetLeft + areaWidth / 2
    private val centerY get() = if (fill) viewHeight / 2 else insetTop + areaHeight / 2

    /** Size of the picture without zoom. */
    val baseWidth: Float get() = videoWidth * baseScale
    val baseHeight: Float get() = videoHeight * baseScale
    private val baseScale: Float
        get() {
            if (viewWidth <= 0 || viewHeight <= 0) return 0f
            val sx = areaWidth / videoWidth
            val sy = areaHeight / videoHeight
            return if (fill) maxOf(sx, sy) else minOf(sx, sy)
        }

    val width get() = baseWidth * zoom
    val height get() = baseHeight * zoom
    val left get() = centerX + panX - width / 2
    val top get() = centerY + panY - height / 2

    fun u(x: Float): Double = if (width <= 0) 0.0 else ((x - left) / width).toDouble()
    fun v(y: Float): Double = if (height <= 0) 0.0 else ((y - top) / height).toDouble()
    fun x(u: Double): Float = left + (u * width).toFloat()
    fun y(v: Double): Float = top + (v * height).toFloat()
    fun contains(x: Float, y: Float) = u(x) in 0.0..1.0 && v(y) in 0.0..1.0

    /** Zooms by [factor] around a point that stays under the fingers, moves by dx, dy and stays inside the picture. */
    fun transformed(factor: Float, focusX: Float, focusY: Float, dx: Float, dy: Float): Viewport {
        val next = (zoom * factor).coerceIn(MIN_ZOOM, MAX_ZOOM)
        val real = next / zoom
        return copy(
            zoom = next,
            panX = (panX + centerX - focusX) * real + focusX - centerX + dx,
            panY = (panY + centerY - focusY) * real + focusY - centerY + dy,
        ).bounded()
    }

    /** No empty border as long as the picture is larger than the view; centred otherwise. */
    fun bounded(): Viewport {
        val limitX = ((width - areaWidth) / 2).coerceAtLeast(0f)
        val limitY = ((height - areaHeight) / 2).coerceAtLeast(0f)
        return copy(panX = panX.coerceIn(-limitX, limitX), panY = panY.coerceIn(-limitY, limitY))
    }

    /** Pans just enough to keep a point of the picture [margin] pixels inside the view. */
    fun revealing(u: Double, v: Double, margin: Float): Viewport {
        if (zoom <= 1f && !fill) return this
        val px = x(u)
        val py = y(v)
        val dx = if (px < margin) margin - px else if (px > viewWidth - margin) viewWidth - margin - px else 0f
        val dy = if (py < margin) margin - py else if (py > viewHeight - margin) viewHeight - margin - py else 0f
        return if (dx == 0f && dy == 0f) this else copy(panX = panX + dx, panY = panY + dy).bounded()
    }

    companion object {
        const val MIN_ZOOM = 1f
        const val MAX_ZOOM = 6f
    }
}
