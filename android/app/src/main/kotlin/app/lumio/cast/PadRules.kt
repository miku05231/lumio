package app.lumio.cast

import app.lumio.core.PadButton

internal object PadRules {
    /** The D-pad as an axis pair: left and up are negative. */
    fun hat(x: Float, y: Float): Int =
        (if (x < -0.5f) PadButton.LEFT else if (x > 0.5f) PadButton.RIGHT else 0) or (if (y < -0.5f) PadButton.UP else if (y > 0.5f) PadButton.DOWN else 0)

    /** 0..65535 on the wire, 1..255 for the motor of the phone. */
    fun amplitude(strength: Int): Int = (strength / 257).coerceIn(1, 255)
}
