package app.lumio.cast.ui

import androidx.compose.animation.ContentTransform
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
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
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.ThemeChoice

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

/** Named motion tokens. A spring is within 2 percent of its goal after about 4 / (damping * sqrt(stiffness)) seconds. */
@Immutable
data class LumioMotion(
    val reduceMotion: Boolean = false,
) {
    val pressDamping = 0.7f
    val pressStiffness = 860f // about 190 ms
    val pressScale = 0.97f
    val settleDamping = 0.82f
    val settleStiffness = 320f // about 270 ms
    val morphDamping = 0.9f
    val morphTotalMs = 420
    val morphStiffness = 156f
    val fadeOutMs = 140
    val fadeInMs = 200
    val staggerMs = 28
    val staggerMax = 8
    val reducedMs = 120
    val ease = CubicBezierEasing(0.2f, 0f, 0f, 1f)

    fun <T> press() = if (reduceMotion) tween<T>(reducedMs) else spring(dampingRatio = pressDamping, stiffness = pressStiffness)
    fun <T> settle() = if (reduceMotion) tween<T>(reducedMs) else spring(dampingRatio = settleDamping, stiffness = settleStiffness)
    fun <T> morph() = if (reduceMotion) tween<T>(reducedMs) else spring(dampingRatio = morphDamping, stiffness = morphStiffness)
    fun enterTransform(): ContentTransform =
        fadeIn(tween(if (reduceMotion) reducedMs else fadeInMs, easing = ease)) togetherWith
            fadeOut(tween(if (reduceMotion) reducedMs else fadeOutMs, easing = ease))
    fun enterMs(solution: Long) = if (reduceMotion) reducedMs else solution.toInt()
    fun staggerDelay(index: Int) = if (reduceMotion) 0 else index.coerceAtMost(staggerMax) * staggerMs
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
    CompositionLocalProvider(LocalLumioColors provides colors, LocalLumioMotion provides LumioMotion(reduceMotion)) {
        MaterialTheme(colorScheme = scheme, typography = LumioType, shapes = LumioShapes, content = content)
    }
}
