package app.lumio.cast.session

/**
 * Pure placement of the glass gamepad in the content area available to the overlay.
 * The UI and the layout checks use the same arithmetic, so a saved default cannot
 * silently start covering one of its neighbours after the viewport changes.
 */
data class PadPlacement(
    val control: OverlayControl,
    val left: Float,
    val top: Float,
    val width: Float,
    val height: Float,
) {
    val right: Float get() = left + width
    val bottom: Float get() = top + height

    fun overlaps(other: PadPlacement): Boolean =
        minOf(right, other.right) - maxOf(left, other.left) > 0.01f &&
            minOf(bottom, other.bottom) - maxOf(top, other.top) > 0.01f
}

/** Sizes are in density independent pixels; positions are fractions of the given area. */
fun padBaseSizeDp(kind: ControlKind): Pair<Float, Float> = when (kind) {
    ControlKind.STICK_LEFT, ControlKind.STICK_RIGHT -> 124f to 124f
    ControlKind.DPAD -> 116f to 116f
    ControlKind.TRIGGER_LEFT, ControlKind.TRIGGER_RIGHT -> 82f to 58f
    else -> 56f to 56f
}

/**
 * Portrait and roomy tablets keep comfortable thumb targets. A short window gives
 * the overlay less vertical space, so both clusters and their max size shrink together.
 * The width divisor includes breathing room for the face-button diamond on compact
 * landscape phones.
 */
fun padFit(widthDp: Float, heightDp: Float): Float =
    if (heightDp < 520f) (widthDp / 720f).coerceIn(0.50f, 0.72f)
    else (widthDp / 600f).coerceIn(0.78f, 1f)

fun padPlacements(layout: OverlayLayout, widthDp: Float, heightDp: Float): List<PadPlacement> {
    val fit = padFit(widthDp, heightDp)
    return layout.controls.filter { it.kind != ControlKind.KEYS && it.kind != ControlKind.MACRO }.map { control ->
        val (baseWidth, baseHeight) = padBaseSizeDp(control.kind)
        val width = baseWidth * control.scale * fit
        val height = baseHeight * control.scale * fit
        val left = (widthDp * control.x - width / 2f).coerceIn(4f, (widthDp - width - 4f).coerceAtLeast(4f))
        val top = (heightDp * control.y - height / 2f).coerceIn(4f, (heightDp - height - 4f).coerceAtLeast(4f))
        PadPlacement(control, left, top, width, height)
    }
}
