package app.lumio.cast

import android.content.ClipDescription

/** Which copies on this phone go to the other side. */
internal object ClipRule {
    const val MAX_PIXELS = 24_000_000L

    fun isNew(about: ClipDescription, last: Long): Boolean = about.timestamp > last

    /** Not what came from the other side, and not what an app marked as secret, such as a password. */
    fun maySend(about: ClipDescription): Boolean =
        about.label?.toString()?.startsWith("流光") != true && about.extras?.getBoolean("android.content.extra.IS_SENSITIVE") != true
}
