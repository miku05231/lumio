package app.lumio.cast.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.SizeTransform
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.LocalIndication
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material3.Icon
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.scale
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Fill
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.ui.input.pointer.pointerInput

val LocalHapticsEnabled = staticCompositionLocalOf { true }

/** The Lumio mark from windows/Lumio.App/Assets/lumio.svg: a dark rounded base and a teal tilted light. */
@Composable
fun BrandMark(modifier: Modifier = Modifier, size: Dp = 40.dp, mono: Color? = null) {
    val colors = LocalLumioColors.current
    Canvas(modifier.size(size).semantics { contentDescription = "流光标志" }) {
        val s = this.size.minDimension / 64f
        scale(s, s, pivot = Offset.Zero) {
            drawPath(Path().apply {
                moveTo(5f, 30f); quadraticTo(5f, 22f, 13f, 22f); lineTo(41f, 22f)
                quadraticTo(49f, 22f, 49f, 30f); lineTo(49f, 49f)
                quadraticTo(49f, 57f, 41f, 57f); lineTo(13f, 57f)
                quadraticTo(5f, 57f, 5f, 49f); close()
            }, mono ?: if (colors.dark) Color(0xFF0F7C75) else Color(0xFF0A6F69), style = Fill)
            drawPath(Path().apply {
                moveTo(20.54f, 12.72f); quadraticTo(22.5f, 6f, 29.5f, 6f); lineTo(54f, 6f)
                quadraticTo(61f, 6f, 59.04f, 12.72f); lineTo(52.46f, 35.28f)
                quadraticTo(50.5f, 42f, 43.5f, 42f); lineTo(19f, 42f)
                quadraticTo(12f, 42f, 13.96f, 35.28f); close()
            }, mono ?: Color(0xFF39C5BB), style = Fill)
        }
    }
}

@Composable
fun LumioCard(
    modifier: Modifier = Modifier,
    shape: RoundedCornerShape = RoundedCornerShape(12.dp),
    color: Color = LocalLumioColors.current.surface,
    border: Boolean = true,
    padding: Dp = 20.dp,
    floating: Boolean = false,
    onClick: (() -> Unit)? = null,
    content: @Composable ColumnScope.() -> Unit,
) {
    val colors = LocalLumioColors.current
    val motion = LocalLumioMotion.current
    val source = remember { MutableInteractionSource() }
    val pressed by source.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (pressed && onClick != null) motion.pressScale else 1f,
        animationSpec = motion.press(), label = "card-press")
    val shapeTint = if (floating) {
        Modifier.shadow(10.dp, shape, clip = false, ambientColor = Color.Black.copy(alpha = 0.16f), spotColor = Color.Black.copy(alpha = 0.18f))
    } else Modifier
    Surface(
        modifier = modifier.scale(scale).then(shapeTint),
        shape = shape, color = color,
        border = if (border) BorderStroke(1.dp, colors.line) else null,
        tonalElevation = 0.dp, shadowElevation = 0.dp,
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .then(if (onClick != null) Modifier.clickable(source, LocalIndication.current, onClick = onClick) else Modifier)
                .padding(padding),
            content = content,
        )
    }
}

@Composable
fun LumioButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    primary: Boolean = true,
    danger: Boolean = false,
    enabled: Boolean = true,
    icon: ImageVector? = null,
    compact: Boolean = false,
    haptic: Boolean = LocalHapticsEnabled.current,
) {
    val colors = LocalLumioColors.current
    val motion = LocalLumioMotion.current
    val source = remember { MutableInteractionSource() }
    val pressed by source.collectIsPressedAsState()
    val haptics = LocalHapticFeedback.current
    val scale by animateFloatAsState(
        targetValue = if (pressed && enabled) motion.pressScale else 1f,
        animationSpec = motion.press(), label = "button-press")
    val shape = RoundedCornerShape(8.dp)
    val bg = when {
        !enabled -> colors.surfaceHigh
        danger -> colors.coral
        primary -> colors.teal
        else -> colors.surfaceHigh
    }
    val fg = when {
        !enabled -> colors.inkFaint
        danger -> if (colors.dark) Color(0xFF2A0A12) else Color.White
        primary -> colors.onTeal
        else -> colors.ink
    }
    val borderColor = if (!enabled || (!primary && !danger)) colors.line else Color.Transparent
    Surface(
        modifier = modifier.scale(scale),
        shape = shape, color = bg, border = BorderStroke(1.dp, borderColor),
        tonalElevation = 0.dp, shadowElevation = 0.dp,
    ) {
        Row(
            modifier = Modifier
                .clickable(source, LocalIndication.current, enabled = enabled, role = Role.Button) {
                    if (haptic) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                    onClick()
                }
                .defaultMinSize(minHeight = if (compact) 40.dp else 52.dp)
                .padding(horizontal = if (compact) 14.dp else 20.dp, vertical = if (compact) 8.dp else 12.dp),
            horizontalArrangement = Arrangement.Center,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (icon != null) {
                Icon(icon, null, tint = fg, modifier = Modifier.size(if (compact) 18.dp else 20.dp))
                Spacer(Modifier.width(8.dp))
            }
            Text(text, style = MaterialTheme.typography.titleMedium.copy(color = fg), maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}

@Composable
fun LumioSwitch(checked: Boolean, onCheckedChange: (Boolean) -> Unit, enabled: Boolean = true) {
    val colors = LocalLumioColors.current
    Switch(
        checked = checked, onCheckedChange = onCheckedChange, enabled = enabled,
        colors = SwitchDefaults.colors(
            checkedThumbColor = colors.onTeal, checkedTrackColor = colors.teal, checkedBorderColor = Color.Transparent,
            uncheckedThumbColor = colors.inkSoft, uncheckedTrackColor = colors.surfaceHigh, uncheckedBorderColor = colors.line,
            disabledCheckedTrackColor = colors.teal.copy(alpha = 0.4f), disabledUncheckedTrackColor = colors.surfaceHigh,
        ),
    )
}

@Composable
fun SettingSwitchRow(
    title: String,
    description: String? = null,
    checked: Boolean,
    onChange: (Boolean) -> Unit,
    enabled: Boolean = true,
    leading: (@Composable () -> Unit)? = null,
) {
    val colors = LocalLumioColors.current
    Row(
        modifier = Modifier.fillMaxWidth().padding(vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (leading != null) { leading(); Spacer(Modifier.width(14.dp)) }
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium))
            if (description != null) {
                Spacer(Modifier.height(2.dp))
                Text(description, style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft, lineHeight = 18.sp))
            }
        }
        Spacer(Modifier.width(12.dp))
        LumioSwitch(checked, onChange, enabled)
    }
}

@Composable
fun SectionTitle(text: String, modifier: Modifier = Modifier, trailing: String? = null) {
    val colors = LocalLumioColors.current
    Row(modifier.fillMaxWidth().padding(top = 4.dp, bottom = 8.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(text, style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft, fontWeight = FontWeight.SemiBold), modifier = Modifier.weight(1f))
        if (trailing != null) Text(trailing, style = MaterialTheme.typography.bodySmall.copy(color = colors.inkFaint))
    }
}

/** A small status dot; only live/attention states may use coral. */
@Composable
fun StatusDot(color: Color, size: Dp = 8.dp, modifier: Modifier = Modifier) {
    Box(modifier.size(size).clip(RoundedCornerShape(50)).background(color))
}

@Composable
fun PillTag(text: String, color: Color? = null, contentColor: Color? = null) {
    val colors = LocalLumioColors.current
    val tint = color ?: colors.tealWash
    val fg = contentColor ?: colors.teal
    Box(
        Modifier.clip(RoundedCornerShape(50)).background(tint).padding(horizontal = 10.dp, vertical = 4.dp),
    ) { Text(text, style = MaterialTheme.typography.bodySmall.copy(color = fg, fontWeight = FontWeight.Medium), maxLines = 1) }
}

@Composable
fun IconBadge(icon: ImageVector, tint: Color? = null, size: Dp = 48.dp) {
    val colors = LocalLumioColors.current
    val fg = tint ?: colors.teal
    Box(
        Modifier.size(size).clip(RoundedCornerShape(12.dp)).background(fg.copy(alpha = if (colors.dark) 0.16f else 0.09f)),
        contentAlignment = Alignment.Center,
    ) { Icon(icon, null, tint = fg, modifier = Modifier.size(size * 0.48f)) }
}

/**
 * Digits roll vertically when their value changes; static glyphs stay put. Tabular figures keep the width steady.
 */
@Composable
fun RollingNumber(
    text: String,
    modifier: Modifier = Modifier,
    style: TextStyle = LocalTextStyle.current,
    color: Color = LocalLumioColors.current.ink,
    reduceMotion: Boolean = LocalLumioMotion.current.reduceMotion,
) {
    val motion = LocalLumioMotion.current
    Row(modifier.semantics { contentDescription = text }, verticalAlignment = Alignment.CenterVertically) {
        text.forEachIndexed { index, ch ->
            if (ch.isDigit()) {
                AnimatedContent(
                    targetState = ch,
                    transitionSpec = {
                        if (reduceMotion) {
                            fadeIn(tween(120)) togetherWith fadeOut(tween(120))
                        } else {
                            (slideInVertically(motion.settle()) { h -> h } + fadeIn(tween(140))) togetherWith
                                (slideOutVertically(motion.settle()) { h -> -h } + fadeOut(tween(140))) using
                                SizeTransform(clip = false)
                        }
                    },
                    label = "roll-$index",
                ) { digit -> Text(digit.toString(), style = style.merge(tabular).copy(color = color)) }
            } else {
                Text(ch.toString(), style = style.merge(tabular).copy(color = color))
            }
        }
    }
}

@Composable
fun PageHeader(title: String, subtitle: String? = null, modifier: Modifier = Modifier, trailing: (@Composable () -> Unit)? = null) {
    val colors = LocalLumioColors.current
    Row(modifier.fillMaxWidth().padding(top = 10.dp, bottom = 14.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.headlineLarge.copy(color = colors.ink))
            if (subtitle != null) {
                Spacer(Modifier.height(4.dp))
                Text(subtitle, style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft))
            }
        }
        if (trailing != null) trailing()
    }
}

@Composable
fun EmptyHint(icon: ImageVector, title: String, body: String, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    Column(modifier.fillMaxWidth().padding(vertical = 36.dp, horizontal = 20.dp), horizontalAlignment = Alignment.CenterHorizontally) {
        IconBadge(icon, colors.inkSoft, 52.dp)
        Spacer(Modifier.height(14.dp))
        Text(title, style = MaterialTheme.typography.titleMedium.copy(color = colors.ink), textAlign = TextAlign.Center)
        Spacer(Modifier.height(4.dp))
        Text(body, style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft), textAlign = TextAlign.Center)
    }
}

/** A soft floating surface used only for elements above the content (session handle, dock sheet, dialogs). */
@Composable
fun FloatingSurface(
    modifier: Modifier = Modifier,
    shape: RoundedCornerShape = RoundedCornerShape(12.dp),
    color: Color = LocalLumioColors.current.surface,
    content: @Composable () -> Unit,
) {
    val colors = LocalLumioColors.current
    val shaped = modifier.shadow(12.dp, shape, clip = false, ambientColor = Color.Black.copy(alpha = 0.2f), spotColor = Color.Black.copy(alpha = 0.22f))
    Surface(modifier = shaped, shape = shape, color = color, border = BorderStroke(1.dp, colors.line), tonalElevation = 0.dp, shadowElevation = 0.dp) { content() }
}

/** Simple tappable row used in settings and sheet lists. */
@Composable
fun ActionRow(
    icon: ImageVector,
    title: String,
    subtitle: String? = null,
    onClick: () -> Unit,
    enabled: Boolean = true,
    tint: Color? = null,
    trailingText: String? = null,
    chevron: Boolean = true,
) {
    val colors = LocalLumioColors.current
    Row(
        Modifier.fillMaxWidth().alpha(if (enabled) 1f else 0.45f).clickable(enabled = enabled, onClick = { if (enabled) onClick() }).padding(vertical = 12.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(icon, null, tint = tint ?: colors.inkSoft, modifier = Modifier.size(22.dp))
        Spacer(Modifier.width(14.dp))
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium))
            if (subtitle != null) Text(subtitle, style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft), maxLines = 2, overflow = TextOverflow.Ellipsis)
        }
        if (trailingText != null) Text(trailingText, style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkFaint))
        if (chevron) { Spacer(Modifier.width(4.dp)); Icon(Icons.Rounded.Check, null, tint = Color.Transparent, modifier = Modifier.size(18.dp)) }
    }
}
