package app.lumio.cast.ui

import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.Easing
import androidx.compose.animation.core.FiniteAnimationSpec
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.ThemeChoice
import kotlin.math.cbrt

/** Every colour in the Android palette comes from docs/DESIGN.md; screens never hard-code a token. */
@Immutable
data class LumioColors(
    val bg: Color,
    val surface: Color,
    val surfaceHigh: Color,
    val line: Color,
    val ink: Color,
    val inkSoft: Color,
    val inkFaint: Color,
    val teal: Color,
    val tealWash: Color,
    val onTeal: Color,
    val coral: Color,
    val amber: Color,
    val dark: Boolean,
)

internal val LightLumio = LumioColors(
    bg = Color(0xFFEEF3F2), surface = Color(0xFFFFFFFF), surfaceHigh = Color(0xFFF7FAF9),
    line = Color(0x1A14302D), ink = Color(0xFF10201F), inkSoft = Color(0xFF4C605E), inkFaint = Color(0xFF71827F),
    teal = Color(0xFF0B8F87), tealWash = Color(0x1A0B8F87), onTeal = Color(0xFFFFFFFF),
    coral = Color(0xFFD63C5E), amber = Color(0xFFA96A00), dark = false,
)

internal val DarkLumio = LumioColors(
    bg = Color(0xFF0C1314), surface = Color(0xFF141D1F), surfaceHigh = Color(0xFF1B2628),
    line = Color(0x17DFF5F2), ink = Color(0xFFE9F3F2), inkSoft = Color(0xFF9DB1AF), inkFaint = Color(0xFF738785),
    teal = Color(0xFF39C5BB), tealWash = Color(0x2439C5BB), onTeal = Color(0xFF04211F),
    coral = Color(0xFFFF6B88), amber = Color(0xFFF2B84B), dark = true,
)

val LocalLumioColors = staticCompositionLocalOf { LightLumio }

/**
 * The one table of everything that moves, with the same numbers as on Windows. A motion starts from where a thing is, so it can be turned round half
 * way; nothing waits for its turn. Each helper ends its spring when less than a pixel is left: the default of Compose is a hundredth of one, which
 * keeps a thing busy for twice the time that anybody can see it move.
 *
 * With [reduceMotion] every way is gone at once and only short fades are left.
 */
@Immutable
data class LumioMotion(
    val reduceMotion: Boolean = false,
) {
    val pressScale = 0.97f
    val pageTravel = 6.dp
    val panelTravel = 28.dp
    /** So much of a new page shows in the very frame of the tap. */
    val pageFrom = 0.4f
    /** The part of a line that a digit travels when it changes. */
    val rollPart = 0.4f

    val inMs = 80
    val outMs = 60
    /** Between the screen of a device in the list and the session in it. */
    val boundsMs = 90
    val wordsMs = 100
    val veilMs = 120
    /** Most connections stand earlier than this, before anybody could have read a word. */
    val patienceMs = 600L
    /** After a change of the picture the last one stays so long without a word. */
    val changeMs = 900L
    /** From the last picture to the first live one. */
    val pictureMs = 100
    val rollMs = 120
    /** The reports about a file come this often, so its bar is always on its way to the newest one. */
    val reportMs = 100
    /** A number that changed a shorter time ago is set and does not roll. */
    val calmMs = 400L

    /** The cubic Bezier (0, 0, 0, 1), written out: 45 percent of the way are done after a tenth of the time. */
    val ease = Easing { x -> cbrt(x).let { it * it * (3f - 2f * it) } }

    private fun <T> move(stiffness: Float, rest: T): FiniteAnimationSpec<T> = if (reduceMotion) snap() else spring(0.9f, stiffness, rest)

    /** Back from a press: about 90 ms. */
    fun press(): FiniteAnimationSpec<Float> = move(2500f, 0.0005f)

    /** Short ways of panels and lists: about 110 ms. */
    fun settleOffset(): FiniteAnimationSpec<IntOffset> = move(SETTLE, IntOffset(1, 1))
    fun settlePoint(): FiniteAnimationSpec<Offset> = move(SETTLE, Offset(1f, 1f))
    fun settleScale(): FiniteAnimationSpec<Float> = move(SETTLE, 0.0005f)

    /** A screen that grows into its session and back: about 200 ms. */
    fun morph(): FiniteAnimationSpec<Rect> = move(625f, Rect(1f, 1f, 1f, 1f))

    fun <T> fade(ms: Int): FiniteAnimationSpec<T> = tween(if (reduceMotion) ms.coerceAtMost(inMs) else ms, easing = ease)
    fun appear(ms: Int = inMs): EnterTransition = fadeIn(fade(ms))
    fun vanish(ms: Int = outMs): ExitTransition = fadeOut(fade(ms))

    /** Even steps towards the newest report. */
    fun follow(): FiniteAnimationSpec<Float> = if (reduceMotion) snap() else tween(reportMs, easing = LinearEasing)

    private companion object { const val SETTLE = 1600f }
}

val LocalLumioMotion = staticCompositionLocalOf { LumioMotion() }

private val LumioType = Typography(
    headlineLarge = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.SemiBold, fontSize = 28.sp, lineHeight = 36.sp, letterSpacing = (-0.3).sp),
    headlineMedium = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.SemiBold, fontSize = 20.sp, lineHeight = 28.sp),
    titleLarge = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.SemiBold, fontSize = 20.sp, lineHeight = 28.sp),
    titleMedium = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.SemiBold, fontSize = 15.sp, lineHeight = 22.sp),
    bodyLarge = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.Normal, fontSize = 15.sp, lineHeight = 22.sp),
    bodyMedium = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.Normal, fontSize = 13.sp, lineHeight = 18.sp),
    bodySmall = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.Normal, fontSize = 12.sp, lineHeight = 16.sp),
    labelLarge = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.SemiBold, fontSize = 15.sp, lineHeight = 22.sp),
    labelMedium = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.Normal, fontSize = 13.sp, lineHeight = 18.sp),
    labelSmall = TextStyle(fontFamily = FontFamily.SansSerif, fontWeight = FontWeight.Normal, fontSize = 12.sp, lineHeight = 16.sp),
)

private val LumioShapes = Shapes(
    extraSmall = RoundedCornerShape(8.dp), small = RoundedCornerShape(8.dp),
    medium = RoundedCornerShape(12.dp), large = RoundedCornerShape(14.dp), extraLarge = RoundedCornerShape(14.dp),
)

/** Numeric labels use this on Text children through [tabular]. */
val tabular = TextStyle(fontFeatureSettings = "tnum")

@Composable
fun LumioTheme(
    choice: ThemeChoice = ThemeChoice.SYSTEM,
    reduceMotion: Boolean = false,
    haptics: Boolean = true,
    content: @Composable () -> Unit,
) {
    val dark = when (choice) {
        ThemeChoice.SYSTEM -> isSystemInDarkTheme()
        ThemeChoice.DARK -> true
        ThemeChoice.LIGHT -> false
    }
    val colors = if (dark) DarkLumio else LightLumio
    val scheme = if (dark) darkColorScheme(
        primary = colors.teal, onPrimary = colors.onTeal, background = colors.bg, onBackground = colors.ink,
        surface = colors.surface, onSurface = colors.ink, surfaceVariant = colors.surfaceHigh, onSurfaceVariant = colors.inkSoft,
        outline = colors.inkFaint, error = colors.coral, onError = colors.bg, secondary = colors.teal, onSecondary = colors.onTeal,
        secondaryContainer = colors.tealWash, onSecondaryContainer = colors.ink, tertiary = colors.amber,
    ) else lightColorScheme(
        primary = colors.teal, onPrimary = colors.onTeal, background = colors.bg, onBackground = colors.ink,
        surface = colors.surface, onSurface = colors.ink, surfaceVariant = colors.surfaceHigh, onSurfaceVariant = colors.inkSoft,
        outline = colors.inkFaint, error = colors.coral, onError = colors.onTeal, secondary = colors.teal, onSecondary = colors.onTeal,
        secondaryContainer = colors.tealWash, onSecondaryContainer = colors.ink, tertiary = colors.amber,
    )
    CompositionLocalProvider(LocalLumioColors provides colors, LocalLumioMotion provides LumioMotion(reduceMotion), LocalHapticsEnabled provides haptics) {
        MaterialTheme(colorScheme = scheme, typography = LumioType, shapes = LumioShapes, content = content)
    }
}
