package app.lumio.cast.ui

import android.os.SystemClock
import android.view.InputDevice
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.window.DialogProperties
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import app.lumio.cast.ScreenStore
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import app.lumio.core.DeviceKind
import app.lumio.core.PairingRequest
import app.lumio.core.RemoteDevice
import kotlinx.coroutines.delay

/** A device: its lit screen, its name, its state. No card around it; the screen is the object. [onMore] is there for devices that can be forgotten. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun DeviceItem(device: RemoteDevice, maxWidth: Dp, onClick: () -> Unit, onWatch: (() -> Unit)?, onMore: (() -> Unit)?, sheet: Modifier, canWake: Boolean, waking: Boolean, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    val (statusText, statusColor) = when {
        waking && !device.online -> "正在唤醒…" to colors.teal
        canWake -> "离线，点一下唤醒并连接" to colors.inkFaint
        !device.online -> "离线" to colors.inkFaint
        device.busy -> "有人正在使用" to colors.coral
        !device.acceptsSessions && device.kind.handheld -> "在线，连接时要对方同意" to colors.teal
        !device.acceptsSessions -> "在线，没有允许连接" to colors.inkFaint
        !device.trusted -> "在线，第一次连接要配对" to colors.teal
        else -> "在线" to colors.teal
    }
    val press = rememberPress()
    Column(
        modifier.fillMaxWidth()
            .combinedClickable(
                remember { MutableInteractionSource() }, null, role = Role.Button, onClickLabel = if (device.online) "连接" else if (canWake) "唤醒并连接" else null,
                onLongClickLabel = if (onMore != null) "忘记这台设备" else null, onLongClick = onMore, onClick = onClick,
            )
            .pressInput(press)
            .semantics(mergeDescendants = true) {},
    ) {
        // Pressed in on its foot; the name below stands still.
        Box(Modifier.pressLayer(press, origin = TransformOrigin(0.5f, 1f))) {
            // A screen that has something to show may be larger than one that is still blank.
            val picture = ScreenStore.of(device.fingerprint)
            LitScreen(device.kind, picture, device.online, maxWidth, if (picture != null) 236.dp else 156.dp, sheet)
        }
        Spacer(Modifier.height(12.dp))
        Row(verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f)) {
                Text(device.name, style = typo.titleMedium.copy(color = colors.ink), maxLines = 1, overflow = TextOverflow.Ellipsis)
                Spacer(Modifier.height(2.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    StatusDot(statusColor, 7.dp)
                    Spacer(Modifier.width(8.dp))
                    Text(statusText, style = typo.bodyMedium.copy(color = colors.inkSoft), maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
            }
            if (onWatch != null) LumioButton("仅观看", onWatch, primary = false, compact = true)
            if (onMore != null) Box(Modifier.size(44.dp).pressable(RoundedCornerShape(50), onClick = onMore), contentAlignment = Alignment.Center) {
                Icon(Icons.Rounded.MoreHoriz, "忘记${device.name}", tint = colors.inkSoft, modifier = Modifier.size(22.dp))
            }
        }
    }
}

/** What can be done with a known device besides connecting: taking it out of the list. */
@Composable
private fun DeviceDialog(device: RemoteDevice?, onForget: (RemoteDevice) -> Unit, onDismiss: () -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    // The window still shows its words while it fades.
    val last = remember { arrayOf<RemoteDevice?>(null) }
    if (device != null) last[0] = device
    LumioDialog(device != null, onDismiss) {
        val of = last[0] ?: return@LumioDialog
        FloatingSurface(Modifier.widthIn(max = 360.dp).fillMaxWidth(), shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.padding(22.dp)) {
                Text("忘记${of.name}？", style = typo.headlineMedium.copy(color = colors.ink))
                Spacer(Modifier.height(8.dp))
                Text(
                    // Who is there stays in sight, like any device nearby.
                    if (of.online) "会取消配对并断开它的连接，它最后的画面也会删掉。它在线时仍会出现在列表里，下次连接要重新配对。" else "会从列表里移除，它最后的画面也会删掉。下次连接要重新配对。",
                    style = typo.bodyMedium.copy(color = colors.inkSoft))
                Spacer(Modifier.height(22.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    LumioButton("取消", onDismiss, Modifier.weight(1f), primary = false)
                    LumioButton("忘记", { onForget(of) }, Modifier.weight(1f), danger = true)
                }
            }
        }
    }
}

/** Six large digits in two groups, the same picture on both devices. */
@Composable
internal fun PairingDigits(code: String, color: Color, modifier: Modifier = Modifier) {
    val clean = code.trim()
    Row(modifier.semantics(mergeDescendants = true) { contentDescription = "配对码 " + clean.toList().joinToString(" ") }, verticalAlignment = Alignment.CenterVertically) {
        for (i in 0 until 6) {
            if (i == 3) Spacer(Modifier.width(18.dp))
            Box(Modifier.width(31.dp), contentAlignment = Alignment.Center) {
                RollingNumber(clean.getOrNull(i)?.toString() ?: "–", style = MaterialTheme.typography.headlineLarge.copy(fontSize = 40.sp, lineHeight = 48.sp, letterSpacing = 0.sp), color = color)
            }
        }
    }
}

private const val DEAF_MS = 600L

/** A host's question to its person: six digits to compare. Shown over every page, since somebody can ask at any time. */
@Composable
internal fun IncomingPairingDialog(request: PairingRequest, onAnswer: (Boolean) -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    // It may come in the middle of a game: only the two buttons answer, not a press that was meant for something else.
    val since = remember(request) { SystemClock.uptimeMillis() }
    fun answer(yes: Boolean) { if (SystemClock.uptimeMillis() - since > DEAF_MS) onAnswer(yes) }
    // The buttons look the way they act.
    var ready by remember(request) { mutableStateOf(false) }
    LaunchedEffect(request) { delay(DEAF_MS); ready = true }
    Dialog(onDismissRequest = {}, properties = DialogProperties(dismissOnBackPress = false, dismissOnClickOutside = false)) {
        FloatingSurface(shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.onPreviewKeyEvent { it.nativeKeyEvent.isFromSource(InputDevice.SOURCE_GAMEPAD) }.padding(24.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                Text("${request.deviceName} 想连接", style = typo.headlineMedium.copy(color = colors.ink), textAlign = TextAlign.Center)
                Spacer(Modifier.height(20.dp))
                PairingDigits(request.code, colors.ink)
                Spacer(Modifier.height(16.dp))
                Text("两边的数字一样，才点允许。以后这台设备连接时不再询问。", style = typo.bodyMedium.copy(color = colors.inkSoft), textAlign = TextAlign.Center)
                Spacer(Modifier.height(24.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    LumioButton("拒绝", { answer(false) }, Modifier.weight(1f), primary = false, enabled = ready)
                    LumioButton("允许", { answer(true) }, Modifier.weight(1f), enabled = ready)
                }
            }
        }
    }
}

/**
 * 设备: nearby screens. Tapping a trusted device starts a session; an untrusted one confirms first.
 */
@Composable
fun DevicesScreen(
    devices: List<RemoteDevice>,
    localDeviceId: String? = null,
    discovering: Boolean = false,
    onRefresh: () -> Unit = {},
    onConnect: (RemoteDevice) -> Unit = {},
    onWatch: (RemoteDevice) -> Unit = {},
    onForget: (RemoteDevice) -> Unit = {},
    /** A sleeping device that a tap may wake. */
    canWake: (RemoteDevice) -> Boolean = { false },
    waking: String? = null,
    modifier: Modifier = Modifier,
    contentPadding: PaddingValues = PaddingValues(horizontal = 20.dp, vertical = 8.dp),
    sharedModifier: @Composable (RemoteDevice) -> Modifier = { Modifier },
) {
    val colors = LocalLumioColors.current
    val motion = LocalLumioMotion.current
    val typo = MaterialTheme.typography
    val sorted = remember(devices, localDeviceId) {
        // This phone has its own page (投屏); here are only the others.
        devices.filter { it.id != localDeviceId }.sortedWith(compareByDescending<RemoteDevice> { it.online }.thenByDescending { it.trusted }.thenBy { it.name.lowercase() })
    }
    var asked by remember { mutableStateOf<String?>(null) }
    val front = LocalPageInFront.current
    LaunchedEffect(front) { if (!front) asked = null }
    DeviceDialog(if (front) sorted.firstOrNull { it.fingerprint == asked && it.trusted } else null, onForget = { asked = null; onForget(it) }, onDismiss = { asked = null })
    BoxWithConstraints(modifier.fillMaxSize()) {
        val wide = maxWidth >= 680.dp
        val columns = if (maxWidth >= 960.dp) 3 else if (wide) 2 else 1
        val itemWidth = minOf((maxWidth - 40.dp - 32.dp * (columns - 1)) / columns, 420.dp)
        LazyVerticalGrid(
            columns = GridCells.Fixed(columns),
            contentPadding = contentPadding,
            horizontalArrangement = Arrangement.spacedBy(32.dp),
            verticalArrangement = Arrangement.spacedBy(32.dp),
            modifier = Modifier.fillMaxSize(),
        ) {
            item(span = { GridItemSpan(maxLineSpan) }) {
                Column(Modifier.fillMaxWidth().padding(horizontal = if (wide) 6.dp else 0.dp)) {
                    PageHeader(
                        title = "设备",
                        subtitle = if (discovering && sorted.isNotEmpty()) "正在查找…" else null,
                        trailing = {
                            Surface(onClick = onRefresh, shape = RoundedCornerShape(50), color = colors.surface, border = androidx.compose.foundation.BorderStroke(1.dp, colors.line), tonalElevation = 0.dp, shadowElevation = 0.dp) {
                                Box(Modifier.size(44.dp), contentAlignment = Alignment.Center) {
                                    Icon(Icons.Rounded.Refresh, "重新发现设备", tint = colors.inkSoft, modifier = Modifier.size(20.dp))
                                }
                            }
                        },
                    )
                }
            }
            if (sorted.isEmpty()) {
                item(span = { GridItemSpan(maxLineSpan) }) {
                    Box(Modifier.padding(top = 48.dp)) {
                        EmptyHint(Icons.Rounded.Devices, "正在找同一网络里的设备", "在另一台电脑或手机上打开流光，它会自己出现在这里。")
                    }
                }
            } else {
                items(sorted, key = { it.id }) { device ->
                    DeviceItem(
                        modifier = Modifier.animateItem(motion.fade(motion.inMs), motion.settleOffset(), motion.fade(motion.outMs)),
                        device = device,
                        maxWidth = itemWidth,
                        sheet = sharedModifier(device),
                        // The digits are compared on the way in, inside the growing screen, as on Windows.
                        onClick = { if (if (device.online) (device.acceptsSessions || device.kind.handheld) && !device.busy else canWake(device)) onConnect(device) },
                        canWake = canWake(device),
                        waking = waking == device.fingerprint,
                        onMore = if (device.trusted) ({ asked = device.fingerprint }) else null,
                        onWatch = if (device.trusted && device.online && device.acceptsSessions && device.busy) ({ onWatch(device) }) else null,
                    )
                }
            }
            item(span = { GridItemSpan(maxLineSpan) }) { Spacer(Modifier.height(8.dp)) }
        }
    }
}
