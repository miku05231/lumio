package app.lumio.cast.ui

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Computer
import androidx.compose.material.icons.rounded.Laptop
import androidx.compose.material.icons.rounded.PhoneAndroid
import androidx.compose.material.icons.rounded.Tablet
import androidx.compose.material3.Icon
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import app.lumio.core.DeviceKind

val ScreenShape = RoundedCornerShape(14.dp)

internal fun kindIcon(kind: DeviceKind) = when (kind) {
    DeviceKind.PC -> Icons.Rounded.Computer
    DeviceKind.LAPTOP -> Icons.Rounded.Laptop
    DeviceKind.PHONE -> Icons.Rounded.PhoneAndroid
    DeviceKind.TABLET -> Icons.Rounded.Tablet
}

private fun aspectOf(kind: DeviceKind) = when (kind) {
    DeviceKind.PHONE -> 9f / 19.5f
    DeviceKind.TABLET -> 4f / 3f
    DeviceKind.LAPTOP -> 16f / 10f
    DeviceKind.PC -> 16f / 9f
}

/**
 * A device as a small lit screen in its true shape, on its own foot: the same object as on Windows.
 * [sheet] goes on the glass itself, the part that grows into the session.
 */
@Composable
fun LitScreen(kind: DeviceKind, picture: ImageBitmap?, lit: Boolean, maxWidth: Dp, maxHeight: Dp, sheet: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val aspect = picture?.let { (it.width.toFloat() / it.height).coerceIn(0.42f, 2.4f) } ?: aspectOf(kind)
    val foot = when (kind) { DeviceKind.PC -> 12.dp; DeviceKind.LAPTOP -> 9.dp; else -> 0.dp }
    val side = if (kind == DeviceKind.LAPTOP) 16.dp else 0.dp
    val fitWidth = minOf((maxHeight - foot).value * aspect, (maxWidth - side).value).dp
    val fitHeight = (fitWidth.value / aspect).dp
    val motion = LocalLumioMotion.current
    val dim = animateFloatAsState(if (lit || picture == null) 0f else 0.58f, motion.fade(motion.veilMs), label = "screen-dim")
    val edge = if (colors.dark) Color(0x26DFF5F2) else Color(0x2614302D)
    val footColor = if (colors.dark) Color(0xFF34474A) else Color(0xFFB3C4C0)
    Column(horizontalAlignment = Alignment.CenterHorizontally) {
        Box(sheet.size(fitWidth, fitHeight).clip(ScreenShape).background(if (colors.dark) Color(0xFF1E2C2E) else Color(0xFFD5E3E0)), contentAlignment = Alignment.Center) {
            if (picture != null) {
                Image(picture, contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
                Box(Modifier.fillMaxSize().drawBehind { drawRect(colors.bg, alpha = dim.value) })
            } else {
                // The leaning edge of the Lumio mark, as on an unlit pane of glass.
                Canvas(Modifier.fillMaxSize()) {
                    drawPath(Path().apply {
                        moveTo(size.width * 0.46f, 0f); lineTo(size.width, 0f); lineTo(size.width, size.height); lineTo(size.width * 0.22f, size.height); close()
                    }, if (colors.dark) Color(0xFF263739) else Color(0xFFE6EFED))
                }
                Icon(kindIcon(kind), null, tint = colors.inkFaint, modifier = Modifier.size(30.dp))
            }
            Box(Modifier.fillMaxSize().border(1.dp, edge, ScreenShape))
        }
        when (kind) {
            DeviceKind.PC -> {
                Box(Modifier.size(34.dp, 8.dp).background(footColor))
                Box(Modifier.size(72.dp, 4.dp).clip(RoundedCornerShape(2.dp)).background(footColor))
            }
            DeviceKind.LAPTOP -> {
                Spacer(Modifier.height(4.dp))
                Box(Modifier.size(fitWidth + side, 5.dp).clip(RoundedCornerShape(3.dp)).background(footColor))
            }
            else -> {}
        }
    }
}
