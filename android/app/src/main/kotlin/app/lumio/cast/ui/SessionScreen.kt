package app.lumio.cast.ui

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.graphics.PixelFormat
import android.os.Build
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import app.lumio.cast.ScreenStore
import android.view.InputDevice
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.core.tween
import androidx.compose.animation.core.Animatable
import android.view.View
import android.view.MotionEvent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.displayCutoutPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Keyboard
import androidx.compose.material.icons.rounded.LinkOff
import androidx.compose.material.icons.rounded.Mouse
import androidx.compose.material.icons.rounded.OpenWith
import androidx.compose.material.icons.rounded.Send
import androidx.compose.material.icons.rounded.SportsEsports
import androidx.compose.material.icons.rounded.SwapHoriz
import androidx.compose.material.icons.rounded.TouchApp
import androidx.compose.material.icons.rounded.Tune
import androidx.compose.material.icons.rounded.VolumeOff
import androidx.compose.material.icons.rounded.VolumeUp
import androidx.compose.material.icons.rounded.Visibility
import androidx.compose.material.icons.rounded.ZoomIn
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import app.lumio.cast.SessionUi
import app.lumio.cast.media.CodecSupport
import app.lumio.cast.session.KeyMap
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.Vk
import app.lumio.core.SessionPhase
import app.lumio.core.ViewerState
import kotlinx.coroutines.delay
import kotlin.math.roundToInt

private val StageInk = Color(0xFF071112)

/**
 * Live remote session. The decoded surface is laid out in the exact rectangle computed by [Viewport], so fit,
 * fill and local zoom are one geometry for the picture, touches, cursor and overlay pads.
 */
@Composable
fun SessionScreen(
    controller: SessionUi,
    onExit: () -> Unit,
    modifier: Modifier = Modifier,
    inPip: Boolean = false,
    stagePreview: (@Composable () -> Unit)? = null,
) {
    val colors = LocalLumioColors.current
    val density = LocalDensity.current
    val motion = LocalLumioMotion.current
    val view = LocalView.current
    val state by controller.stateFlow.collectAsState()
    var boxSize by remember { mutableStateOf(IntSize.Zero) }
    val handle = remember { HandlePlace() }
    var surface by remember { mutableStateOf<Surface?>(null) }
    var stageView by remember { mutableStateOf<SurfaceView?>(null) }
    val fingerprint = controller.device.fingerprint
    var leaving by remember { mutableStateOf(false) }
    // The last picture goes back into the device's screen.
    val leave: () -> Unit = {
        if (!leaving) {
            leaving = true
            ScreenStore.take(fingerprint, stageView.takeIf { controller.stateFlow.value.hasPicture }) { onExit() }
        }
    }
    LaunchedEffect(state.hasPicture) {
        // Also now and then, for sessions that the other side ends.
        while (state.hasPicture) { delay(4_000); ScreenStore.take(fingerprint, stageView); delay(26_000) }
    }
    val vp = controller.viewport
    val format = state.format

    val surfaceCallback = remember(controller) {
        object : SurfaceHolder.Callback {
            override fun surfaceCreated(holder: SurfaceHolder) {
                try { holder.setFormat(PixelFormat.OPAQUE) } catch (_: Exception) {}
                surface = holder.surface
                controller.setSurface(holder.surface)
            }
            override fun surfaceChanged(holder: SurfaceHolder, f: Int, w: Int, h: Int) {
                surface = holder.surface
                controller.setSurface(holder.surface)
            }
            override fun surfaceDestroyed(holder: SurfaceHolder) {
                surface = null
                controller.setSurface(null)
            }
        }
    }

    LaunchedEffect(format?.width, format?.height) {
        val f = format ?: return@LaunchedEffect
        controller.viewport = controller.viewport.copy(videoWidth = f.width, videoHeight = f.height).bounded()
    }
    LaunchedEffect(format?.fps, surface) {
        val f = format ?: return@LaunchedEffect
        val s = surface ?: return@LaunchedEffect
        if (Build.VERSION.SDK_INT >= 30) {
            try { s.setFrameRate(f.fps.toFloat(), Surface.FRAME_RATE_COMPATIBILITY_DEFAULT) } catch (_: Exception) {}
        }
        applyPreferredFps(view, f.fps)
    }
    DisposableEffect(controller) {
        onDispose {
            resetPreferredFps(view)
            try { controller.releasePhysicalPad() } catch (_: Exception) {}
        }
    }

    val canControl = state.phase == SessionPhase.STREAMING && state.caps.input &&
        state.controlling && !state.watching && !state.viewOnly
    val overlayPanelsOpen = controller.sheetOpen || controller.qualityOpen || controller.keyboardOpen || controller.layoutPanelOpen
    val touchActive = canControl && !overlayPanelsOpen && !controller.mouseCaptured

    BoxWithConstraints(
        modifier.fillMaxSize().background(StageInk)
            .onSizeChanged { sz ->
                boxSize = sz
                if (sz.width > 0 && sz.height > 0) {
                    controller.viewport = controller.viewport.copy(
                        viewWidth = sz.width.toFloat(), viewHeight = sz.height.toFloat(),
                    ).bounded()
                }
            },
    ) {
        // 1. Hardware decoded picture. Only this rectangle is handed to MediaCodec.
        Box(Modifier.fillMaxSize().clipToBounds()) {
            if (vp.width > 0.5f && vp.height > 0.5f) {
                val stageModifier = Modifier
                    .offset { IntOffset(vp.left.roundToInt(), vp.top.roundToInt()) }
                    .size(with(density) { vp.width.toDp() }, with(density) { vp.height.toDp() })
                if (stagePreview != null) {
                    // JVM screenshots pass an illustrated stand-in; devices never do and get SurfaceView.
                    Box(stageModifier.clipToBounds()) { stagePreview() }
                } else {
                    AndroidView(
                        factory = { ctx ->
                            SurfaceView(ctx).apply {
                                stageView = this
                                keepScreenOn = true
                                setBackgroundColor(android.graphics.Color.BLACK)
                                holder.addCallback(surfaceCallback)
                            }
                        },
                        modifier = stageModifier,
                        update = { it.keepScreenOn = true },
                    )
                }
            }
            // The still picture stays until the first new one, so the way in is never black.
            if (state.phase != SessionPhase.STREAMING || !state.hasPicture) SessionBackdrop(ScreenStore.of(controller.device.fingerprint), Modifier.matchParentSize())
        }

        // 2. Remote cursor or the local pointer for the virtual trackpad / mouse.
        if (!inPip && state.phase == SessionPhase.STREAMING) {
            val bitmap = controller.cursorBitmap
            if (controller.cursorVisible && bitmap != null) {
                Image(
                    bitmap = bitmap, contentDescription = null,
                    modifier = Modifier
                        .offset {
                            IntOffset(
                                (vp.left + vp.width * controller.pointerU - controller.cursorHotX).roundToInt(),
                                (vp.top + vp.height * controller.pointerV - controller.cursorHotY).roundToInt(),
                            )
                        }
                        .size(with(density) { bitmap.width.toDp() }, with(density) { bitmap.height.toDp() }),
                )
            } else if (controller.touchMode != TouchMode.DIRECT && state.hasPicture && !controller.pointerHidden) {
                Box(
                    Modifier
                        .offset {
                            IntOffset(
                                (vp.left + vp.width * controller.pointerU - 11.dp.toPx()).roundToInt(),
                                (vp.top + vp.height * controller.pointerV - 11.dp.toPx()).roundToInt(),
                            )
                        }
                        .size(22.dp).border(1.5.dp, Color(0xE6FFFFFF), CircleShape),
                    contentAlignment = Alignment.Center,
                ) { Box(Modifier.size(7.dp).background(colors.teal, CircleShape)) }
            }
        }

        // 3. Finger layer. It lives below the floating controls, so any control hit goes to the control.
        if (!inPip && touchActive) {
            Box(
                Modifier.fillMaxSize().pointerInput(controller, state.phase, state.caps.input, state.viewOnly, state.controlling, state.watching) {
                    val active = mutableSetOf<Long>()
                    try {
                        awaitPointerEventScope {
                            while (true) {
                                val event = awaitPointerEvent()
                                val now = controller.engineMs()
                                for (change in event.changes) {
                                    val id = change.id.value
                                    val known = active.contains(id)
                                    if (change.pressed && !known) {
                                        controller.engine.down(id, change.position.x, change.position.y, change.pressure, now)
                                        active.add(id)
                                        change.consume()
                                    } else if (change.pressed && known) {
                                        if (change.position.x != change.previousPosition.x || change.position.y != change.previousPosition.y) {
                                            controller.engine.move(id, change.position.x, change.position.y, change.pressure, now)
                                            change.consume()
                                        }
                                    } else if (!change.pressed && known) {
                                        controller.engine.up(id, change.position.x, change.position.y, now)
                                        active.remove(id)
                                        change.consume()
                                    }
                                }
                            }
                        }
                    } finally {
                        controller.engine.cancel()
                    }
                },
            )
        } else if (!inPip && controller.mouseCaptured) {
            // Any touch gives the pointer back to Android.
            Box(Modifier.fillMaxSize().pointerInput(controller) { detectTapGestures { controller.releaseMouseCapture() } })
        }
        // A focused child view owns Android's pointer capture; captured events are relative and
        // never hit the Compose tree, so they are forwarded straight to the active session.
        if (!inPip && controller.mouseCaptured) {
            AndroidView(
                factory = { ctx -> PointerCaptureView(ctx, controller) },
                modifier = Modifier.size(1.dp).align(Alignment.TopStart),
            )
        }

        // 4. Waiting for the first decoded frame.
        if (state.phase == SessionPhase.STREAMING && !state.hasPicture && !inPip) {
            Surface(
                Modifier.align(Alignment.Center), shape = RoundedCornerShape(12.dp), color = Color(0xE60C1718),
                border = BorderStroke(1.dp, Color.White.copy(alpha = 0.08f)),
            ) {
                Row(Modifier.padding(horizontal = 16.dp, vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                    CircularProgressIndicator(Modifier.size(16.dp), color = Color(0xFF39C5BB), strokeWidth = 2.dp)
                    Spacer(Modifier.width(10.dp))
                    Text("正在接收第一帧…", style = MaterialTheme.typography.bodyMedium.copy(color = Color(0xFFE9F3F2)))
                }
            }
        }

        // 5. Everything the thumb can touch.
        val shortWindow = maxHeight < 520.dp
        if (!inPip && state.phase == SessionPhase.STREAMING) {
            Box(Modifier.matchParentSize().displayCutoutPadding()) {
                // In short landscape windows the top HUD and the shoulder triggers would share
                // the same strip; keep the editable control layer below the header there.
                val overlayGutter = shortWindow && canControl && (controller.padVisible || controller.keysVisible)
                val controlLayerModifier = if (shortWindow) {
                    Modifier.matchParentSize().padding(top = 74.dp, start = if (overlayGutter) 62.dp else 0.dp)
                } else Modifier.matchParentSize()
                if (canControl) {
                    if (controller.padVisible) GamepadOverlay(controller, controlLayerModifier)
                    if (controller.keysVisible) KeysOverlay(controller, controlLayerModifier)
                }
                val passive = state.watching || !state.controlling || state.viewOnly
                var fresh by remember { mutableStateOf(true) }
                LaunchedEffect(state.hasPicture) { if (state.hasPicture) { delay(3_000); fresh = false } }
                AnimatedVisibility(
                    visible = fresh || passive || controller.sheetOpen || controller.showStats || controller.mouseCaptured,
                    enter = fadeIn(tween(motion.fadeInMs)) + slideInVertically(motion.settle()) { -it }, exit = fadeOut(tween(motion.fadeOutMs)) + slideOutVertically(motion.settle()) { -it },
                    modifier = Modifier.align(Alignment.TopStart),
                ) { TopSessionBar(controller, state, Modifier.padding(start = 12.dp, top = 10.dp, end = 12.dp)) }
                val hasOverlayToolbar = canControl && (controller.padVisible || controller.keysVisible)
                if (hasOverlayToolbar) {
                    OverlayToolbar(
                        controller,
                        modifier = Modifier.align(Alignment.TopCenter).padding(top = 54.dp),
                    )
                }
                SessionNotice(
                    text = controller.notice,
                    onDismiss = { if (controller.notice != null) controller.notice = null },
                    modifier = Modifier.align(Alignment.TopCenter)
                        .padding(top = if (hasOverlayToolbar) 102.dp else 56.dp, start = 16.dp, end = 16.dp),
                )
                if (controller.mouseCaptured) {
                    Surface(
                        Modifier.align(Alignment.TopCenter).padding(top = 56.dp), shape = RoundedCornerShape(8.dp),
                        color = Color(0xE60C1718), border = BorderStroke(1.dp, Color(0xFFF2B84B).copy(alpha = 0.35f)),
                    ) {
                        Row(Modifier.padding(horizontal = 12.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Rounded.Mouse, null, tint = Color(0xFFF2B84B), modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(8.dp))
                            Text("鼠标已交给远端 · 轻触屏幕可释放", style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2)))
                        }
                    }
                }
                if (!controller.sheetOpen && !controller.keyboardOpen && !controller.mouseCaptured) {
                    SessionHandle(
                        controller = controller,
                        place = handle,
                        containerSize = boxSize,
                        modifier = Modifier.align(Alignment.TopStart),
                    )
                }
                AnimatedVisibility(
                    visible = controller.sheetOpen, modifier = Modifier.align(Alignment.BottomCenter),
                    enter = slideInVertically(motion.settle()) { it } + fadeIn(tween(motion.fadeInMs)), exit = slideOutVertically(tween(motion.fadeOutMs, easing = motion.ease)) { it / 2 } + fadeOut(tween(motion.fadeOutMs)),
                ) {
                    DockSheet(
                        controller = controller,
                        canControl = canControl,
                        onDismiss = { controller.sheetOpen = false },
                        onDisconnect = leave,
                    )
                }
                if (controller.keyboardOpen) {
                    KeyboardPanel(controller, Modifier.align(Alignment.BottomCenter))
                }
                if (controller.layoutPanelOpen) {
                    // The editors draw their own panel above the dock; keep the dock closed while they are open.
                }
            }
        } else if (!inPip && state.phase != SessionPhase.STREAMING) {
            SessionConnectionOverlay(state = state, onExit = leave, modifier = Modifier.matchParentSize())
        }

        if (!inPip && controller.qualityOpen) QualityDialog(controller, state)
    }
}

@Composable
internal fun SessionBackdrop(picture: ImageBitmap?, modifier: Modifier = Modifier) {
    val veil = remember { Animatable(if (picture == null) 1f else 0f) }
    val motion = LocalLumioMotion.current
    LaunchedEffect(Unit) { veil.animateTo(1f, tween(if (motion.reduceMotion) motion.reducedMs else 360, easing = motion.ease)) }
    Box(modifier.background(Color.Black)) {
        if (picture != null) Image(picture, null, Modifier.fillMaxSize(), contentScale = ContentScale.Fit)
        Box(Modifier.fillMaxSize().background(Color(0xFF0A1214).copy(alpha = (if (picture == null) 1f else 0.8f) * veil.value)))
    }
}

/** What happens until the picture is there: plain words over the screen that is just growing. */
@Composable
internal fun SessionConnectionOverlay(state: ViewerState, onExit: () -> Unit, modifier: Modifier = Modifier) {
    val motion = LocalLumioMotion.current
    val typo = MaterialTheme.typography
    val ink = DarkLumio.ink
    val soft = DarkLumio.inkSoft
    val name = state.deviceName.ifBlank { "对方设备" }
    // The words need the whole width, so they wait until the screen has nearly arrived.
    val shown = remember { Animatable(0f) }
    LaunchedEffect(Unit) { shown.animateTo(1f, tween(if (motion.reduceMotion) motion.reducedMs else 240, if (motion.reduceMotion) 0 else 260, motion.ease)) }
    Column(
        modifier.fillMaxSize().displayCutoutPadding().navigationBarsPadding().verticalScroll(rememberScrollState()).padding(24.dp).graphicsLayer { alpha = shown.value },
        horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center,
    ) {
        val title = when (state.phase) {
            SessionPhase.PAIRING -> "在${name}上点允许"
            SessionPhase.CONNECTING, SessionPhase.STARTING -> "正在连接$name"
            SessionPhase.RECONNECTING -> "连接中断，正在重连"
            else -> "连接已断开"
        }
        val note = when (state.phase) {
            SessionPhase.PAIRING -> "先看两边的数字是不是一样"
            SessionPhase.CONNECTING, SessionPhase.STARTING -> state.waiting
            SessionPhase.RECONNECTING -> state.waiting ?: "请确认${name}还在同一个网络里"
            else -> state.endReason?.takeIf { it.isNotBlank() } ?: "${name}结束了这次连接"
        }
        if (state.phase == SessionPhase.CONNECTING || state.phase == SessionPhase.STARTING || state.phase == SessionPhase.RECONNECTING) {
            CircularProgressIndicator(Modifier.size(28.dp), color = if (state.phase == SessionPhase.RECONNECTING) DarkLumio.amber else DarkLumio.teal, strokeWidth = 2.5.dp)
            Spacer(Modifier.height(20.dp))
        }
        Text(title, style = typo.headlineMedium.copy(color = ink), textAlign = TextAlign.Center)
        if (note != null) {
            Spacer(Modifier.height(6.dp))
            Text(note, style = typo.bodyMedium.copy(color = soft), textAlign = TextAlign.Center)
        }
        if (state.phase == SessionPhase.PAIRING) {
            Spacer(Modifier.height(24.dp))
            PairingDigits(state.pairingCode.orEmpty(), ink)
        }
        Spacer(Modifier.height(28.dp))
        val ended = title == "连接已断开"
        Surface(
            onClick = onExit, shape = RoundedCornerShape(8.dp), color = DarkLumio.surfaceHigh,
            border = BorderStroke(1.dp, DarkLumio.line), modifier = Modifier.heightIn(min = 48.dp),
        ) {
            Box(Modifier.heightIn(min = 48.dp).padding(horizontal = 24.dp), contentAlignment = Alignment.Center) {
                Text(if (ended) "返回设备" else if (state.phase == SessionPhase.RECONNECTING) "断开" else "取消", style = typo.titleMedium.copy(color = ink))
            }
        }
    }
}

@Composable
private fun TopSessionBar(controller: SessionUi, state: ViewerState, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val sessionName = buildString {
        append(state.deviceName.ifBlank { "远程设备" })
        if (state.viewerCount > 1) append(" · ${state.viewerCount} 人同看")
    }
    val passiveLabel = when {
        state.watching || !state.controlling -> "旁观"
        state.viewOnly || !state.caps.input -> "仅观看"
        else -> null
    }
    Column(modifier.fillMaxWidth(), horizontalAlignment = Alignment.Start) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
            Surface(Modifier.weight(1f, fill = false), shape = RoundedCornerShape(8.dp), color = Color(0xCC0C1718), border = BorderStroke(1.dp, Color.White.copy(alpha = 0.09f))) {
                Row(Modifier.widthIn(max = 228.dp).padding(horizontal = 10.dp, vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.size(6.dp).background(Color(0xFF39C5BB), CircleShape))
                    Spacer(Modifier.width(7.dp))
                    Text(sessionName, style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2), fontWeight = FontWeight.SemiBold), maxLines = 1, overflow = TextOverflow.Ellipsis)
                    if (passiveLabel != null) {
                        Spacer(Modifier.width(8.dp))
                        Box(Modifier.size(1.dp).height(11.dp).background(Color.White.copy(alpha = 0.18f)))
                        Spacer(Modifier.width(8.dp))
                        Text(passiveLabel, style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFF2B84B), fontWeight = FontWeight.SemiBold), maxLines = 1)
                    }
                }
            }
            // Only useful with a real mouse.
            if (hasPhysicalMouse() && state.phase == SessionPhase.STREAMING && state.caps.input && !state.viewOnly && state.controlling && !state.watching) {
                MouseCaptureChip(controller)
            }
        }
        if (controller.showStats) {
            Spacer(Modifier.height(6.dp))
            Surface(shape = RoundedCornerShape(8.dp), color = Color(0xCC0C1718), border = BorderStroke(1.dp, Color.White.copy(alpha = 0.09f))) {
                Text(
                    controller.statsLine(state.stats),
                    style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2), fontFeatureSettings = "tnum"),
                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp), maxLines = 1,
                )
            }
        }
        if (controller.showStats && state.format != null && state.hasPicture) {
            Spacer(Modifier.height(6.dp))
            val f = state.format!!
            Text(
                "${f.width} × ${f.height} · ${f.codec.label} · ${state.stats.decoderName.ifBlank { "硬件解码" }}",
                style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFB8CAC8), fontFeatureSettings = "tnum"),
                modifier = Modifier.background(Color(0x990C1718), RoundedCornerShape(8.dp)).padding(horizontal = 8.dp, vertical = 4.dp),
                maxLines = 1, overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

private fun hasPhysicalMouse(): Boolean = InputDevice.getDeviceIds().any { id ->
    InputDevice.getDevice(id)?.let { !it.isVirtual && it.supportsSource(InputDevice.SOURCE_MOUSE) } == true
}

@Composable
private fun MouseCaptureChip(controller: SessionUi) {
    val active = controller.mouseCaptured
    val background = if (active) Color(0xFF39C5BB) else Color(0xCC0C1718)
    val foreground = if (active) Color(0xFF04211F) else Color(0xFFE9F3F2)
    Surface(
        modifier = Modifier
            .clip(RoundedCornerShape(8.dp))
            .clickable { controller.toggleMouseCapture() }
            .semantics { contentDescription = if (active) "释放实体鼠标" else "捕获实体鼠标" },
        shape = RoundedCornerShape(8.dp),
        color = background,
        border = BorderStroke(1.dp, if (active) Color.Transparent else Color.White.copy(alpha = 0.14f)),
    ) {
        Row(Modifier.padding(horizontal = 10.dp, vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(Icons.Rounded.Mouse, null, tint = foreground, modifier = Modifier.size(15.dp))
            Spacer(Modifier.width(6.dp))
            Text(
                if (active) "释放鼠标" else "捕获鼠标",
                style = MaterialTheme.typography.bodySmall.copy(color = foreground, fontWeight = FontWeight.SemiBold),
                maxLines = 1,
            )
        }
    }
}

/**
 * Tiny focused child of the Compose host. It owns Android's relative pointer stream while the
 * user has handed the mouse to the remote device; leaving the session detaches and releases it.
 */
private class PointerCaptureView(context: Context, private val controller: SessionUi) : View(context) {
    init {
        isFocusable = true
        isFocusableInTouchMode = true
        importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        setBackgroundColor(android.graphics.Color.TRANSPARENT)
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        post {
            if (!isAttachedToWindow || !controller.mouseCaptured) return@post
            val focused = requestFocus()
            if (!focused) {
                controller.releaseMouseCapture()
                controller.notice = "系统没有把焦点交给鼠标控制，可以改用触控板。"
                return@post
            }
            try {
                requestPointerCapture()
            } catch (_: Exception) {
                controller.releaseMouseCapture()
                controller.notice = "这台设备不支持鼠标捕获，可以改用触控板。"
            }
        }
    }

    override fun onCapturedPointerEvent(event: MotionEvent): Boolean = controller.capturedPointerEvent(event)

    override fun onDetachedFromWindow() {
        try {
            if (hasPointerCapture()) releasePointerCapture()
        } catch (_: Exception) {}
        super.onDetachedFromWindow()
    }
}

@Composable
private fun SessionNotice(text: String?, onDismiss: () -> Unit, modifier: Modifier = Modifier) {
    LaunchedEffect(text) {
        text ?: return@LaunchedEffect
        delay(3600)
        onDismiss()
    }
    AnimatedVisibility(visible = text != null, modifier = modifier, enter = fadeIn(), exit = fadeOut()) {
        Surface(shape = RoundedCornerShape(8.dp), color = Color(0xF00C1718), border = BorderStroke(1.dp, Color.White.copy(alpha = 0.10f))) {
            Text(text.orEmpty(), style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2)), modifier = Modifier.padding(horizontal = 14.dp, vertical = 9.dp), textAlign = TextAlign.Center)
        }
    }
}

@Composable
private fun OverlayToolbar(controller: SessionUi, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val keys = controller.keysVisible && !controller.padVisible
    val editing = if (keys) controller.keysEditing else controller.padEditing
    val title = if (keys) "快捷键" else "虚拟手柄"
    FloatingSurface(modifier, shape = RoundedCornerShape(12.dp)) {
        Row(
            Modifier.pointerInput(Unit) {
                awaitPointerEventScope { while (true) awaitPointerEvent().changes.forEach { it.consume() } }
            }.padding(start = 14.dp, end = 6.dp, top = 4.dp, bottom = 4.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(title, style = MaterialTheme.typography.bodySmall.copy(color = colors.ink, fontWeight = FontWeight.SemiBold))
            Spacer(Modifier.width(8.dp))
            if (editing) {
                Text(
                    "重置", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft, fontWeight = FontWeight.Medium),
                    modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable {
                        if (keys) { controller.resetKeys(); controller.editingKeyId = null } else { controller.resetPad(); controller.editingPadId = null }
                    }.padding(horizontal = 10.dp, vertical = 8.dp),
                )
                Surface(shape = RoundedCornerShape(8.dp), color = colors.teal) {
                    Text(
                        "完成", style = MaterialTheme.typography.bodySmall.copy(color = colors.onTeal, fontWeight = FontWeight.SemiBold),
                        modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable {
                            if (keys) { controller.keysEditing = false; controller.layoutPanelOpen = false; controller.editingKeyId = null }
                            else { controller.padEditing = false; controller.layoutPanelOpen = false; controller.editingPadId = null }
                        }.padding(horizontal = 12.dp, vertical = 8.dp),
                    )
                }
            } else {
                Surface(shape = RoundedCornerShape(8.dp), color = colors.tealWash) {
                    Text(
                        "编辑布局", style = MaterialTheme.typography.bodySmall.copy(color = colors.teal, fontWeight = FontWeight.SemiBold),
                        modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable {
                            if (keys) { controller.keysEditing = true; controller.editingKeyId = null } else { controller.padEditing = true; controller.editingPadId = null }
                        }.padding(horizontal = 12.dp, vertical = 8.dp),
                    )
                }
            }
        }
    }
}

/** Where the handle rests. Kept outside of it, because it goes away while a sheet is open. */
private class HandlePlace {
    var onLeft by mutableStateOf(true)
    var fractionY by mutableFloatStateOf(0.38f)
}

/** A round handle that hugs either edge; drag it down the edge and it remembers that side for the session. */
@Composable
private fun SessionHandle(controller: SessionUi, place: HandlePlace, containerSize: IntSize, modifier: Modifier = Modifier) {
    val density = LocalDensity.current
    val haptics = LocalHapticFeedback.current
    val hapticsEnabled = LocalHapticsEnabled.current
    val diameter = 46.dp
    val diameterPx = with(density) { diameter.toPx() }
    var dragging by remember { mutableStateOf(false) }
    var dragX by remember { mutableFloatStateOf(0f) }
    var dragY by remember { mutableFloatStateOf(0f) }
    val width = containerSize.width.toFloat()
    val height = containerSize.height.toFloat()
    val edge = 12.dp.value * density.density
    val restX = if (place.onLeft) edge else (width - diameterPx - edge).coerceAtLeast(0f)
    val restY = ((height - diameterPx).coerceAtLeast(0f) * place.fractionY)
    val y = restY + dragY
    val x = restX
    val shownX = if (dragging) (x + dragX).coerceIn(edge, (width - diameterPx - edge).coerceAtLeast(0f)) else restX
    val shownY = if (dragging) y.coerceIn(0f, (height - diameterPx).coerceAtLeast(0f)) else restY
    Box(
        modifier.offset { IntOffset(shownX.roundToInt(), shownY.roundToInt()) }.size(diameter)
            .pointerInput(containerSize, place.onLeft, place.fractionY) {
                detectDragGestures(
                    onDragStart = { dragging = true; dragX = 0f; dragY = 0f },
                    onDragEnd = {
                        val centerX = x + dragX + diameterPx / 2f
                        place.onLeft = centerX < width / 2f
                        place.fractionY = ((restY + dragY) / (height - diameterPx).coerceAtLeast(1f)).coerceIn(0.08f, 0.88f)
                        dragging = false
                    },
                    onDragCancel = { dragging = false; dragX = 0f; dragY = 0f },
                ) { _, amount -> dragX += amount.x; dragY += amount.y }
            }
            .clip(CircleShape).clickable {
                if (hapticsEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                controller.sheetOpen = true
            },
        contentAlignment = Alignment.Center,
    ) {
        FloatingSurface(Modifier.size(diameter), shape = CircleShape) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { BrandMark(size = 25.dp) }
        }
    }
}

private enum class DockAction { MODE, QUALITY, ZOOM, VIEW_ONLY, KEYBOARD, GAMEPAD, SHORTCUTS, AUDIO, ZOOM_ONLY, DISCONNECT }

private data class DockTileSpec(
    val action: DockAction,
    val icon: ImageVector,
    val label: String,
    val value: String,
    val active: Boolean = false,
    val danger: Boolean = false,
    val enabled: Boolean = true,
)

@Composable
private fun DockTile(spec: DockTileSpec, onClick: () -> Unit) {
    val colors = LocalLumioColors.current
    val motion = LocalLumioMotion.current
    val haptics = LocalHapticFeedback.current
    val hapticsEnabled = LocalHapticsEnabled.current
    val tint = when {
        !spec.enabled -> colors.inkFaint
        spec.danger -> colors.coral
        spec.active -> colors.teal
        else -> colors.ink
    }
    val bg = when {
        spec.active -> colors.tealWash
        else -> Color.Transparent
    }
    val source = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    val pressed by source.collectIsPressedAsState()
    val scale by androidx.compose.animation.core.animateFloatAsState(
        targetValue = if (pressed && spec.enabled) motion.pressScale else 1f,
        animationSpec = motion.press(), label = "dock-tile-press",
    )
    Surface(
        modifier = Modifier.fillMaxWidth().heightIn(min = 76.dp).graphicsLayer { scaleX = scale; scaleY = scale }.clip(RoundedCornerShape(12.dp))
            .clickable(enabled = spec.enabled, interactionSource = source, indication = null, role = androidx.compose.ui.semantics.Role.Button) {
                if (spec.enabled) {
                    if (hapticsEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                    onClick()
                }
            },
        shape = RoundedCornerShape(12.dp), color = bg,
    ) {
        Column(
            Modifier.fillMaxWidth().padding(horizontal = 4.dp, vertical = 10.dp),
            horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center,
        ) {
            Icon(spec.icon, contentDescription = null, tint = tint, modifier = Modifier.size(22.dp))
            Spacer(Modifier.height(5.dp))
            Text(spec.label, style = MaterialTheme.typography.bodySmall.copy(color = tint, fontWeight = FontWeight.SemiBold, lineHeight = 16.sp), maxLines = 1, textAlign = TextAlign.Center)
            Text(spec.value, style = MaterialTheme.typography.bodySmall.copy(color = if (spec.active) colors.teal else colors.inkSoft, fontSize = 11.sp, lineHeight = 15.sp), maxLines = 1, overflow = TextOverflow.Ellipsis, textAlign = TextAlign.Center)
        }
    }
}

/** The sheet always contains the same nine controls: mode, quality, zoom, keyboard, gamepad, shortcuts, sound, pan-only, disconnect. */
@Composable
private fun DockSheet(controller: SessionUi, canControl: Boolean, onDismiss: () -> Unit, onDisconnect: () -> Unit, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val state by controller.stateFlow.collectAsState()
    val vp = controller.viewport
    val zoomLabel = when {
        vp.zoom > 1.01f -> "放大 ${"%.1f".format(vp.zoom)}×"
        vp.fill -> "铺满屏幕"
        else -> "适应屏幕"
    }
    val modeLabel = when (controller.touchMode) {
        TouchMode.DIRECT -> "直接触控"
        TouchMode.MOUSE -> "鼠标指针"
        TouchMode.TRACKPAD -> "触控板"
    }
    BoxWithConstraints(modifier.fillMaxWidth(), contentAlignment = Alignment.BottomCenter) {
        val columns = if ((maxWidth > 520.dp && maxHeight < 520.dp) || maxWidth >= 720.dp) 5 else 3
        val sheetWidth = maxWidth.coerceAtMost(620.dp)
        val tiles = buildList {
            add(DockTileSpec(DockAction.MODE, Icons.Rounded.TouchApp, "触控方式", modeLabel, active = true, enabled = canControl))
            add(DockTileSpec(DockAction.QUALITY, Icons.Rounded.Tune, "画质", "${vp.videoWidth} × ${vp.videoHeight}", enabled = true))
            add(DockTileSpec(DockAction.ZOOM, Icons.Rounded.ZoomIn, "缩放", zoomLabel, active = vp.fill || vp.zoom > 1.01f))
            if (state.controlling && !state.watching) {
                add(DockTileSpec(
                    DockAction.VIEW_ONLY, Icons.Rounded.Visibility, "观看模式",
                    if (state.viewOnly) "只看画面" else "可操作", active = state.viewOnly,
                    enabled = state.phase == SessionPhase.STREAMING,
                ))
            }
            add(DockTileSpec(DockAction.KEYBOARD, Icons.Rounded.Keyboard, "键盘", if (controller.keyboardOpen) "输入中" else "文字与快捷键", active = controller.keyboardOpen, enabled = canControl))
            add(DockTileSpec(DockAction.GAMEPAD, Icons.Rounded.SportsEsports, "游戏手柄", if (controller.padVisible) "已显示" else "触感按键", active = controller.padVisible, enabled = canControl))
            add(DockTileSpec(DockAction.SHORTCUTS, Icons.Rounded.Send, "快捷键", if (controller.keysVisible) "已显示" else "复制 · 粘贴 · 撤销", active = controller.keysVisible, enabled = canControl))
            add(DockTileSpec(DockAction.AUDIO, if (controller.audioOn) Icons.Rounded.VolumeUp else Icons.Rounded.VolumeOff, "声音", if (controller.audioOn) "电脑声音" else "已静音", active = controller.audioOn, enabled = true))
            add(DockTileSpec(DockAction.ZOOM_ONLY, Icons.Rounded.OpenWith, "只缩放", if (controller.zoomOnly) "只看画面" else "同时可操作", active = controller.zoomOnly, enabled = canControl))
            add(DockTileSpec(DockAction.DISCONNECT, Icons.Rounded.LinkOff, "断开连接", "返回设备", danger = true))
        }
        FloatingSurface(Modifier.width(sheetWidth).padding(horizontal = 8.dp, vertical = 6.dp), shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.fillMaxWidth().navigationBarsPadding().padding(start = 12.dp, end = 12.dp, top = 10.dp, bottom = 12.dp)) {
                Row(Modifier.fillMaxWidth().padding(start = 4.dp, bottom = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f)) {
                        Text(controller.device.name.ifBlank { "远程会话" }, style = MaterialTheme.typography.titleLarge.copy(color = colors.ink), maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    Box(
                        Modifier.size(38.dp).clip(CircleShape).background(colors.surfaceHigh).clickable { onDismiss() }
                            .semanticsLabel("收起会话控制"),
                        contentAlignment = Alignment.Center,
                    ) { Icon(Icons.Rounded.Close, contentDescription = "收起", tint = colors.inkSoft, modifier = Modifier.size(19.dp)) }
                }
                // Build rows explicitly so every tile has equal weight and the ninth tile fills the last row cleanly.
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    tiles.chunked(columns).forEach { row ->
                        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            row.forEach { spec ->
                                Box(Modifier.weight(1f)) {
                                    DockTile(spec) {
                                        when (spec.action) {
                                            DockAction.MODE -> {
                                                val modes = TouchMode.entries
                                                controller.changeTouchMode(modes[(controller.touchMode.ordinal + 1) % modes.size])
                                            }
                                            DockAction.QUALITY -> controller.qualityOpen = true
                                            DockAction.ZOOM -> {
                                                val cur = controller.viewport
                                                if (cur.zoom <= 1.01f && !cur.fill) controller.toggleFill()
                                                else if (cur.zoom <= 1.01f) {
                                                    controller.toggleFill()
                                                    controller.viewport = controller.viewport.copy(zoom = 1.6f).bounded()
                                                } else controller.resetZoom()
                                            }
                                            DockAction.VIEW_ONLY -> controller.changeViewOnly(!state.viewOnly)
                                            // What these open lies under the sheet, so the sheet makes room.
                                            DockAction.KEYBOARD -> { controller.keyboardOpen = !controller.keyboardOpen; controller.sheetOpen = false }
                                            DockAction.GAMEPAD -> { controller.padVisible = !controller.padVisible; if (controller.padVisible) controller.sheetOpen = false }
                                            DockAction.SHORTCUTS -> { controller.changeKeysVisible(!controller.keysVisible); if (controller.keysVisible) controller.sheetOpen = false }
                                            DockAction.AUDIO -> controller.setAudio(!controller.audioOn)
                                            DockAction.ZOOM_ONLY -> controller.changeZoomOnly(!controller.zoomOnly)
                                            DockAction.DISCONNECT -> { controller.sheetOpen = false; onDisconnect() }
                                        }
                                    }
                                }
                            }
                            repeat(columns - row.size) { Spacer(Modifier.weight(1f)) }
                        }
                    }
                }
            }
        }
    }
}

private fun Modifier.semanticsLabel(label: String): Modifier = this.then(Modifier.semantics { contentDescription = label })

/** Quality, bitrate, frame-rate, smooth decode and stats. */
@Composable
private fun QualityDialog(controller: SessionUi, state: ViewerState) {
    val colors = LocalLumioColors.current
    var bitrate by remember { mutableIntStateOf(controller.bitrateNow) }
    var fps by remember { mutableIntStateOf(controller.fpsNow) }
    val decides = state.controlling && !state.watching
    Dialog(onDismissRequest = { controller.qualityOpen = false }, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Box(Modifier.fillMaxSize().padding(20.dp), contentAlignment = Alignment.Center) {
            FloatingSurface(Modifier.widthIn(max = 430.dp).fillMaxWidth(), shape = RoundedCornerShape(14.dp)) {
                Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        IconBadge(Icons.Rounded.Tune, colors.teal, 38.dp)
                        Spacer(Modifier.width(12.dp))
                        Column(Modifier.weight(1f)) {
                            Text("画质与会话", style = MaterialTheme.typography.titleLarge.copy(color = colors.ink))
                            Text("只影响这次会话，默认值在设置里", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft))
                        }
                        IconButton(onClick = { controller.qualityOpen = false }) { Icon(Icons.Rounded.Close, "关闭画质设置", tint = colors.inkSoft) }
                    }
                    Spacer(Modifier.height(14.dp))
                    if (decides) {
                        Text("码率上限", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                        Spacer(Modifier.height(8.dp))
                        listOf(0 to "自动", 4000 to "4 Mbps", 8000 to "8 Mbps", 12000 to "12 Mbps", 20000 to "20 Mbps").chunked(3).forEach { row ->
                            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                row.forEach { (value, label) ->
                                    OptionChip(label, bitrate == value, Modifier.weight(1f)) { bitrate = value; controller.setBitrate(value) }
                                }
                                if (row.size < 3) Spacer(Modifier.weight(1f))
                            }
                            Spacer(Modifier.height(8.dp))
                        }
                        Spacer(Modifier.height(8.dp))
                        Text("帧率", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                        Spacer(Modifier.height(8.dp))
                        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            listOf(30, 60, 90, 120).forEach { value ->
                                OptionChip("$value fps", fps == value, Modifier.weight(1f)) { fps = value; controller.setFps(value) }
                            }
                        }
                        Spacer(Modifier.height(6.dp))
                        Text("帧率不会超过这台设备的屏幕刷新率。", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkFaint))
                        Spacer(Modifier.height(12.dp))
                    } else {
                        Text("你在观看，码率和帧率由控制的人决定。", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft))
                        Spacer(Modifier.height(12.dp))
                    }
                    SettingSwitchRow(title = "铺满屏幕", description = "裁掉黑边，铺满后可以拖动画面查看边缘", checked = controller.viewport.fill, onChange = { controller.toggleFill() })
                    SettingSwitchRow(title = "平滑解码", description = "让帧间隔更均匀，略微增加延迟", checked = controller.smooth, onChange = { controller.changeSmooth(it) })
                    SettingSwitchRow(title = "显示实时数据", description = "在画面顶部显示帧率、码率与延迟", checked = controller.showStats, onChange = { controller.setStats(it) })
                    if (state.controlling && !state.watching) {
                        Spacer(Modifier.height(10.dp))
                        Box(Modifier.fillMaxWidth().height(1.dp).background(colors.line))
                        Spacer(Modifier.height(12.dp))
                        Text("会话与安全", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                        Spacer(Modifier.height(6.dp))
                        SettingSwitchRow(
                            title = "观看模式",
                            description = "只看画面，不向对方发送触控、键盘、手柄或剪贴板。",
                            checked = state.viewOnly,
                            onChange = { controller.changeViewOnly(it) },
                        )
                        if (state.caps.muteHost) {
                            SettingSwitchRow(
                                title = "被控端静音",
                                description = "${controller.device.name} 的扬声器静音，声音仍会传到这台手机。",
                                checked = state.muteHost,
                                onChange = { controller.changeMuteHost(it) },
                            )
                        }
                        if (state.caps.lockOnEnd) {
                            SettingSwitchRow(
                                title = "断开后锁定",
                                description = "本次会话结束后，自动锁定 ${controller.device.name} 的屏幕。",
                                checked = state.lockOnEnd,
                                onChange = { controller.changeLockOnEnd(it) },
                            )
                        }
                    }
                    Spacer(Modifier.height(8.dp))
                    LumioButton("完成", onClick = { controller.qualityOpen = false }, modifier = Modifier.fillMaxWidth())
                }
            }
        }
    }
}

@Composable
private fun OptionChip(label: String, selected: Boolean, modifier: Modifier = Modifier, onClick: () -> Unit) {
    val colors = LocalLumioColors.current
    Surface(modifier = modifier,
        shape = RoundedCornerShape(8.dp), color = if (selected) colors.tealWash else colors.surfaceHigh,
        border = BorderStroke(1.dp, if (selected) colors.teal.copy(alpha = 0.55f) else colors.line),
    ) {
        Text(
            label, style = MaterialTheme.typography.bodySmall.copy(color = if (selected) colors.teal else colors.inkSoft, fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal),
            modifier = Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).clickable(role = androidx.compose.ui.semantics.Role.Button, onClick = onClick)
                .padding(horizontal = 12.dp, vertical = 10.dp),
            textAlign = TextAlign.Center,
        )
    }
}

/** On-screen keyboard for committed text (Chinese IME input arrives as a whole phrase) plus quick keys. */
@Composable
private fun KeyboardPanel(controller: SessionUi, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    var text by rememberSaveable { mutableStateOf("") }
    val focus = remember { FocusRequester() }
    val keyboard = LocalSoftwareKeyboardController.current
    LaunchedEffect(Unit) {
        try { focus.requestFocus(); keyboard?.show() } catch (_: Exception) {}
    }
    Box(modifier.fillMaxWidth().imePadding().navigationBarsPadding().padding(horizontal = 8.dp, vertical = 6.dp), contentAlignment = Alignment.BottomCenter) {
        FloatingSurface(Modifier.widthIn(max = 560.dp).fillMaxWidth(), shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.fillMaxWidth().padding(14.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("键盘", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink), modifier = Modifier.weight(1f))
                    Text(
                        "收起", style = MaterialTheme.typography.bodySmall.copy(color = colors.teal, fontWeight = FontWeight.SemiBold),
                        modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable { controller.keyboardOpen = false; keyboard?.hide() }.padding(8.dp),
                    )
                }
                Spacer(Modifier.height(8.dp))
                OutlinedTextField(
                    value = text,
                    onValueChange = { text = it.replace("\n", "") },
                    modifier = Modifier.fillMaxWidth().focusRequester(focus),
                    placeholder = { Text("输入中文或英文…", style = MaterialTheme.typography.bodyMedium) },
                    textStyle = MaterialTheme.typography.bodyLarge,
                    singleLine = true,
                    shape = RoundedCornerShape(8.dp),
                    keyboardOptions = KeyboardOptions(imeAction = ImeAction.Send),
                    keyboardActions = KeyboardActions(onSend = { if (text.isNotBlank()) { controller.sendText(text); text = "" } }),
                    colors = OutlinedTextFieldDefaults.colors(
                        focusedContainerColor = colors.surfaceHigh, unfocusedContainerColor = colors.surfaceHigh,
                        focusedBorderColor = colors.teal, unfocusedBorderColor = colors.line,
                        cursorColor = colors.teal, focusedTextColor = colors.ink, unfocusedTextColor = colors.ink,
                        focusedPlaceholderColor = colors.inkFaint, unfocusedPlaceholderColor = colors.inkFaint,
                    ),
                )
                Spacer(Modifier.height(8.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("确认后整段发送，不会把拼音拆成字母。", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.weight(1f))
                    Spacer(Modifier.width(8.dp))
                    LumioButton("发送", onClick = { if (text.isNotBlank()) { controller.sendText(text); text = "" } }, enabled = text.isNotBlank(), icon = Icons.Rounded.Send, compact = true)
                }
                Spacer(Modifier.height(10.dp))
                listOf("Esc" to Vk.ESC, "Tab" to Vk.TAB, "Enter" to Vk.ENTER, "退格" to Vk.BACK, "←" to Vk.LEFT, "↑" to Vk.UP, "↓" to Vk.DOWN, "→" to Vk.RIGHT, "Del" to Vk.DELETE).chunked(5).forEach { row ->
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        row.forEach { (label, vk) ->
                            Surface(Modifier.weight(1f), shape = RoundedCornerShape(8.dp), color = colors.surfaceHigh, border = BorderStroke(1.dp, colors.line)) {
                                Text(
                                    label, style = MaterialTheme.typography.bodySmall.copy(color = colors.ink, fontWeight = FontWeight.Medium),
                                    modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable { controller.sendKey(vk) }.padding(horizontal = 4.dp, vertical = 10.dp).fillMaxWidth(),
                                    textAlign = TextAlign.Center,
                                )
                            }
                        }
                    }
                    Spacer(Modifier.height(8.dp))
                }
            }
        }
    }
}

// ---------------------------------------------------------------- Android display refresh helpers

private fun Context.findActivity(): Activity? {
    var context: Context? = this
    while (context is ContextWrapper) {
        if (context is Activity) return context
        context = context.baseContext
    }
    return null
}

private fun applyPreferredFps(view: View, fps: Int) {
    try {
        val activity = view.context.findActivity() ?: return
        @Suppress("DEPRECATION")
        val display = if (Build.VERSION.SDK_INT >= 30) activity.display else activity.windowManager.defaultDisplay
        val modes = display?.supportedModes ?: return
        // Requested fps is the whole-frame floor of the panel rate, so allow that one-frame rounding gap.
        val best = modes.filter { it.refreshRate >= 24f && it.refreshRate <= fps + 1f }.maxByOrNull { it.refreshRate } ?: return
        val attrs = activity.window.attributes
        if (attrs.preferredDisplayModeId != best.modeId) {
            attrs.preferredDisplayModeId = best.modeId
            activity.window.attributes = attrs
        }
    } catch (_: Exception) {}
}

private fun resetPreferredFps(view: View) {
    try {
        val activity = view.context.findActivity() ?: return
        val attrs = activity.window.attributes
        if (attrs.preferredDisplayModeId != 0) { attrs.preferredDisplayModeId = 0; activity.window.attributes = attrs }
    } catch (_: Exception) {}
}
