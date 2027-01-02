package app.lumio.cast.ui

import androidx.compose.ui.platform.LocalContext
import android.os.Looper
import android.os.Handler
import android.hardware.input.InputManager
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
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.VectorConverter
import androidx.compose.animation.core.animate
import androidx.compose.animation.core.animateFloatAsState
import android.view.View
import android.view.MotionEvent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.EnterExitState
import androidx.compose.animation.EnterTransition
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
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
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.layout
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.round
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.zIndex
import app.lumio.cast.SessionUi
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.Vk
import app.lumio.core.SessionPhase
import app.lumio.core.SessionStats
import app.lumio.core.ViewerState
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlin.math.roundToInt

private val StageInk = Color(0xFF071112)
private val VeilInk = Color(0xFF0A1214)
private val NoStats = SessionStats()

// What lies over the picture, from below: what is just leaving, the layer that takes the touches, everything that can be used.
private const val LEAVING = 1f
private const val TOUCHES = 2f
private const val CONTROLS = 3f

/**
 * Live remote session. The decoded surface is laid out in the exact rectangle computed by [Viewport], so fit,
 * fill and local zoom are one geometry for the picture, touches, cursor and overlay pads.
 *
 * What changes with every frame or every second (viewport, pointer, statistics) is read where it is laid out or drawn, not in this body.
 */
@Composable
fun SessionScreen(
    controller: SessionUi,
    onExit: () -> Unit,
    modifier: Modifier = Modifier,
    inPip: Boolean = false,
    /** The person has ended it. What is drawn from now on is only the way home. */
    leaving: Boolean = false,
    stagePreview: (@Composable () -> Unit)? = null,
) {
    val view = LocalView.current
    val quiet = remember(controller) { controller.stateFlow.map { it.copy(stats = NoStats) }.distinctUntilChanged() }
    val state by quiet.collectAsState(remember(controller) { controller.stateFlow.value.copy(stats = NoStats) })
    val handle = remember { HandlePlace() }
    var surface by remember { mutableStateOf<Surface?>(null) }
    var stageView by remember { mutableStateOf<SurfaceView?>(null) }
    val fingerprint = controller.device.fingerprint
    LaunchedEffect(state.hasPicture) {
        // Also now and then, for sessions that the other side ends.
        while (state.hasPicture) { delay(4_000); ScreenStore.take(fingerprint, stageView); delay(26_000) }
    }
    LaunchedEffect(controller) {
        // The last picture goes back into the device's screen. The way out leads over the sheet, so it is taken here and nobody has to wait for it then.
        snapshotFlow { controller.sheetOpen }.collect { open -> if (open && controller.pictureShown) ScreenStore.take(fingerprint, stageView) }
    }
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

    // Another size of the picture needs a new decoder, and the last picture stays on the stage until it shows one. Only a longer wait is worth the cover.
    val motion = LocalLumioMotion.current
    val streams = state.phase == SessionPhase.STREAMING
    var waited by remember(controller) { mutableStateOf(true) }
    LaunchedEffect(controller, streams, controller.pictureShown) {
        if (streams && !controller.pictureShown && !waited) delay(motion.changeMs)
        waited = !(streams && controller.pictureShown)
    }

    val streaming = state.phase == SessionPhase.STREAMING && !leaving
    val canControl = streaming && state.caps.input &&
        state.controlling && !state.watching && !state.viewOnly

    BoxWithConstraints(
        modifier.fillMaxSize().background(StageInk)
            .onSizeChanged { sz ->
                handle.area = sz
                if (sz.width > 0 && sz.height > 0) {
                    controller.viewport = controller.viewport.copy(
                        viewWidth = sz.width.toFloat(), viewHeight = sz.height.toFloat(),
                    ).bounded()
                }
            },
    ) {
        // 1. Hardware decoded picture. Only this rectangle is handed to MediaCodec.
        Box(Modifier.fillMaxSize().clipToBounds()) {
            if (stagePreview != null) {
                // JVM screenshots pass an illustrated stand-in; devices never do and get SurfaceView.
                Box(Modifier.pictureRectangle(controller).clipToBounds()) { stagePreview() }
            } else {
                AndroidView(
                    factory = { ctx ->
                        SurfaceView(ctx).apply {
                            stageView = this
                            keepScreenOn = true
                            // No background: the view draws it after it has cut the hole for the picture, so it would hide the picture.
                            holder.addCallback(surfaceCallback)
                        }
                    },
                    modifier = Modifier.pictureRectangle(controller),
                    update = { it.keepScreenOn = true },
                )
            }
        }

        // 2. Remote cursor or the local pointer for the virtual trackpad / mouse.
        if (!inPip && streaming) PointerMark(controller, state.hasPicture)

        // 3. What fills the time until a picture has been shown.
        SessionCover(
            state = state, fingerprint = fingerprint, covered = !streams || (!controller.pictureShown && waited),
            leaving = leaving, words = !inPip, onExit = onExit, modifier = Modifier.matchParentSize(),
        )

        // 4. Finger layer. It lives below the floating controls, so any control hit goes to the control.
        if (!inPip && streaming) TouchLayer(controller, state, canControl)
        if (!inPip && !leaving) MouseCapture(controller, Modifier.align(Alignment.TopStart))

        // 5. Everything the thumb can touch.
        if (!inPip) SessionControls(controller, state, live = streaming, canControl = canControl, short = maxHeight < 520.dp, handle = handle, onDisconnect = onExit)
        QualityDialog(controller, state, visible = !inPip && !leaving)
    }
}

/** Puts the picture where the viewport has it. Read while measuring: a pinch composes nothing, and the first frame after a turn of the phone is right. */
private fun Modifier.pictureRectangle(controller: SessionUi): Modifier = layout { measurable, constraints ->
    val vp = controller.viewport.copy(viewWidth = constraints.maxWidth.toFloat(), viewHeight = constraints.maxHeight.toFloat()).bounded()
    val picture = measurable.measure(Constraints.fixed(vp.width.roundToInt(), vp.height.roundToInt()))
    layout(constraints.maxWidth, constraints.maxHeight) { picture.place(vp.left.roundToInt(), vp.top.roundToInt()) }
}

@Composable
private fun PointerMark(controller: SessionUi, hasPicture: Boolean) {
    val density = LocalDensity.current
    val bitmap = controller.cursorBitmap
    if (controller.cursorVisible && bitmap != null) {
        Image(
            bitmap = bitmap, contentDescription = null,
            modifier = Modifier
                .offset {
                    val vp = controller.viewport
                    IntOffset(
                        (vp.left + vp.width * controller.pointerU - controller.cursorHotX).roundToInt(),
                        (vp.top + vp.height * controller.pointerV - controller.cursorHotY).roundToInt(),
                    )
                }
                .size(with(density) { bitmap.width.toDp() }, with(density) { bitmap.height.toDp() }),
        )
    } else if (controller.touchMode != TouchMode.DIRECT && hasPicture && !controller.pointerHidden) {
        Box(
            Modifier
                .offset {
                    val vp = controller.viewport
                    IntOffset(
                        (vp.left + vp.width * controller.pointerU - 11.dp.toPx()).roundToInt(),
                        (vp.top + vp.height * controller.pointerV - 11.dp.toPx()).roundToInt(),
                    )
                }
                .size(22.dp).border(1.5.dp, Color(0xE6FFFFFF), CircleShape),
            contentAlignment = Alignment.Center,
        ) { Box(Modifier.size(7.dp).background(LocalLumioColors.current.teal, CircleShape)) }
    }
}

/** Takes every touch that no control has taken. It is there even when nobody may control, so that what fades away below it cannot be hit. */
@Composable
private fun TouchLayer(controller: SessionUi, state: ViewerState, canControl: Boolean) {
    val layer = Modifier.fillMaxSize().zIndex(TOUCHES)
    when {
        // Any touch gives the pointer back to Android.
        controller.mouseCaptured -> Box(layer.pointerInput(controller) { detectTapGestures { controller.releaseMouseCapture() } })
        // Beside the sheet lies the picture. A tap there closes the sheet and is not for the other side.
        controller.sheetOpen -> Box(layer.pointerInput(controller) { detectTapGestures { controller.sheetOpen = false } })
        canControl && !controller.qualityOpen && !controller.keyboardOpen && !controller.layoutPanelOpen -> Box(
            layer.pointerInput(controller, state.phase, state.caps.input, state.viewOnly, state.controlling, state.watching) {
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
        else -> Box(layer.pointerInput(Unit) {})
    }
}

/**
 * A focused child view owns Android's pointer capture; captured events are relative and
 * never hit the Compose tree, so they are forwarded straight to the active session.
 */
@Composable
private fun MouseCapture(controller: SessionUi, modifier: Modifier) {
    if (controller.mouseCaptured) AndroidView(factory = { ctx -> PointerCaptureView(ctx, controller) }, modifier = modifier.size(1.dp))
}

/**
 * Comes and goes over the picture. While it goes it lies under the layer that takes the touches: it can still be seen, but no longer be hit.
 */
@Composable
private fun Panel(visible: Boolean, modifier: Modifier, travel: Dp = 0.dp, content: @Composable () -> Unit) {
    val motion = LocalLumioMotion.current
    val way = if (motion.reduceMotion) 0 else with(LocalDensity.current) { travel.roundToPx() }
    AnimatedVisibility(
        visible = visible, modifier = modifier.zIndex(if (visible) CONTROLS else LEAVING),
        enter = motion.appear() + slideInVertically(motion.settleOffset()) { way },
        exit = motion.vanish() + slideOutVertically(motion.fade(motion.outMs)) { way },
    ) { content() }
}

/** Everything the thumb can touch. It is not [live] while the connection is interrupted and on the way home. */
@Composable
private fun BoxScope.SessionControls(
    controller: SessionUi, state: ViewerState, live: Boolean, canControl: Boolean, short: Boolean, handle: HandlePlace, onDisconnect: () -> Unit,
) {
    val motion = LocalLumioMotion.current
    val clear = Modifier.displayCutoutPadding()
    val pad = canControl && controller.padVisible
    val keys = canControl && controller.keysVisible
    // In short landscape windows the top HUD and the shoulder triggers would share
    // the same strip; keep the editable control layer below the header there.
    val layer = Modifier.matchParentSize().then(clear).then(if (short) Modifier.padding(top = 74.dp, start = 62.dp) else Modifier)
    Panel(pad, layer) { GamepadOverlay(controller, Modifier.fillMaxSize(), live = pad) }
    Panel(keys, layer) { KeysOverlay(controller, Modifier.fillMaxSize()) }

    val passive = state.watching || !state.controlling || state.viewOnly
    var fresh by remember(live) { mutableStateOf(true) }
    LaunchedEffect(live, state.hasPicture) { if (live && state.hasPicture) { delay(3_000); fresh = false } }
    Panel(
        live && (fresh || passive || controller.sheetOpen || controller.showStats || controller.mouseCaptured),
        Modifier.align(Alignment.TopStart).then(clear), travel = -motion.panelTravel,
    ) { TopSessionBar(controller, state, Modifier.padding(start = 12.dp, top = 10.dp, end = 12.dp)) }
    Panel(pad || keys, Modifier.align(Alignment.TopCenter).then(clear)) {
        // The margins are inside, or the shadow would be cut off while it fades.
        OverlayToolbar(controller, Modifier.padding(start = 16.dp, top = 54.dp, end = 16.dp, bottom = 16.dp))
    }
    SessionNotice(
        text = controller.notice.takeIf { live },
        onDismiss = { if (controller.notice != null) controller.notice = null },
        modifier = Modifier.align(Alignment.TopCenter).then(clear)
            .padding(top = if (pad || keys) 102.dp else 56.dp, start = 16.dp, end = 16.dp),
    )
    Panel(live && controller.mouseCaptured, Modifier.align(Alignment.TopCenter).then(clear).padding(top = 56.dp)) {
        Surface(
            shape = RoundedCornerShape(8.dp),
            color = Color(0xE60C1718), border = BorderStroke(1.dp, Color(0xFFF2B84B).copy(alpha = 0.35f)),
        ) {
            Row(Modifier.padding(horizontal = 12.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                Icon(Icons.Rounded.Mouse, null, tint = Color(0xFFF2B84B), modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(8.dp))
                Text("鼠标已交给远端 · 轻触屏幕可释放", style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2)))
            }
        }
    }
    Panel(
        live && !controller.sheetOpen && !controller.keyboardOpen && !controller.mouseCaptured,
        Modifier.align(Alignment.TopStart).then(clear).offset { (handle.moved ?: handle.rest(this)).round() },
    ) { SessionHandle(controller, handle) }
    Panel(live && controller.sheetOpen, Modifier.align(Alignment.BottomCenter).then(clear), travel = motion.panelTravel) {
        DockSheet(
            controller = controller,
            state = state,
            canControl = canControl,
            onDismiss = { controller.sheetOpen = false },
            onDisconnect = onDisconnect,
        )
    }
    val typing = live && controller.keyboardOpen
    Panel(typing, Modifier.align(Alignment.BottomCenter).then(clear)) { KeyboardPanel(controller, typing) }
}

/**
 * What lies over the stage until a picture of this connection has really been shown: the last one of the device, a veil and plain words. They leave
 * together, so the stage is never black. On the way home only the picture is left, from the first frame on, because the surface cannot shrink with
 * the screen around it.
 */
@Composable
private fun SessionCover(
    state: ViewerState, fingerprint: String, covered: Boolean, leaving: Boolean, words: Boolean, onExit: () -> Unit, modifier: Modifier = Modifier,
) {
    val motion = LocalLumioMotion.current
    // The words go with what they said last, not with the news that the session is over.
    val said = remember { arrayOf(state) }
    if (!leaving) said[0] = state
    AnimatedVisibility(
        visible = covered || leaving, modifier = modifier,
        enter = if (leaving) EnterTransition.None else motion.appear(motion.veilMs), exit = motion.vanish(motion.pictureMs),
    ) {
        // There from the start: the screen grows with the last picture of the device in it. When a connection breaks, the whole cover fades in.
        val growing = remember { transition.currentState == EnterExitState.Visible }
        val picture = ScreenStore.of(fingerprint)
        // Over that picture veil and words come only when it takes longer, or when somebody has to do something.
        val plain = state.phase == SessionPhase.CONNECTING || state.phase == SessionPhase.STARTING || state.phase == SessionPhase.STREAMING
        var patient by remember { mutableStateOf(growing && picture != null) }
        LaunchedEffect(plain) {
            if (plain) delay(motion.patienceMs)
            patient = false
        }
        Box(Modifier.fillMaxSize().background(if (picture == null) VeilInk else Color.Black)) {
            if (picture != null) Image(picture, null, Modifier.fillMaxSize(), contentScale = ContentScale.Fit)
            AnimatedVisibility(visible = !leaving && !(patient && plain), modifier = Modifier.fillMaxSize(), enter = EnterTransition.None, exit = motion.vanish()) {
                if (picture != null) {
                    val veil = remember { Animatable(if (growing) 0f else 1f) }
                    LaunchedEffect(Unit) { veil.animateTo(1f, motion.fade(motion.veilMs)) }
                    Box(Modifier.fillMaxSize().drawBehind { drawRect(VeilInk, alpha = 0.8f * veil.value) })
                }
                if (words) SessionConnectionOverlay(said[0], growing, onExit)
            }
        }
    }
}

/** What happens until the picture is there: plain words over the screen that is just growing. */
@Composable
internal fun SessionConnectionOverlay(state: ViewerState, growing: Boolean, onExit: () -> Unit, modifier: Modifier = Modifier) {
    val motion = LocalLumioMotion.current
    val typo = MaterialTheme.typography
    val ink = DarkLumio.ink
    val soft = DarkLumio.inkSoft
    val name = state.deviceName.ifBlank { "对方设备" }
    // They are laid out in the full width from the start, so they can come together with the growth.
    val shown = remember { Animatable(if (growing) 0f else 1f) }
    LaunchedEffect(Unit) { shown.animateTo(1f, motion.fade(motion.wordsMs)) }
    Column(
        modifier.fillMaxSize().displayCutoutPadding().navigationBarsPadding().verticalScroll(rememberScrollState()).padding(24.dp).graphicsLayer { alpha = shown.value },
        horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center,
    ) {
        val title = when (state.phase) {
            SessionPhase.PAIRING -> "在${name}上点允许"
            SessionPhase.CONNECTING, SessionPhase.STARTING, SessionPhase.STREAMING -> "正在连接$name"
            SessionPhase.RECONNECTING -> "连接中断，正在重连"
            else -> "连接已断开"
        }
        val note = when (state.phase) {
            SessionPhase.PAIRING -> "先看两边的数字是不是一样"
            SessionPhase.CONNECTING, SessionPhase.STARTING -> state.waiting
            SessionPhase.STREAMING -> "正在接收第一帧…"
            SessionPhase.RECONNECTING -> state.waiting ?: "请确认${name}还在同一个网络里"
            else -> state.endReason?.takeIf { it.isNotBlank() } ?: "${name}结束了这次连接"
        }
        val ended = title == "连接已断开"
        if (!ended && state.phase != SessionPhase.PAIRING) {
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
        // Only what can be seen can be pressed: the second half of a double tap on the device must not cancel what the first one began. As soon as
        // the stream runs, touches are for the other side and the handle leads to the end of the session, so the button goes before the words do.
        val seen by remember { derivedStateOf { shown.value > 0.5f } }
        val waiting = state.phase != SessionPhase.STREAMING
        val button = animateFloatAsState(if (waiting) 1f else 0f, motion.fade(motion.outMs), label = "cancel")
        Surface(
            onClick = onExit, enabled = seen && waiting, shape = RoundedCornerShape(8.dp), color = DarkLumio.surfaceHigh,
            border = BorderStroke(1.dp, DarkLumio.line), modifier = Modifier.heightIn(min = 48.dp).graphicsLayer { alpha = button.value },
        ) {
            Box(Modifier.heightIn(min = 48.dp).padding(horizontal = 24.dp), contentAlignment = Alignment.Center) {
                Text(if (ended) "返回设备" else if (state.phase == SessionPhase.RECONNECTING) "断开" else "取消", style = typo.titleMedium.copy(color = ink))
            }
        }
    }
}

@Composable
private fun TopSessionBar(controller: SessionUi, state: ViewerState, modifier: Modifier = Modifier) {
    val mouse = physicalMouse()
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
            if (mouse && state.phase == SessionPhase.STREAMING && state.caps.input && !state.viewOnly && state.controlling && !state.watching) {
                MouseCaptureChip(controller)
            }
        }
        if (controller.showStats) SessionNumbers(controller)
    }
}

/** The only place that reads the statistics, which change every second. */
@Composable
private fun SessionNumbers(controller: SessionUi) {
    val state by controller.stateFlow.collectAsState()
    Spacer(Modifier.height(6.dp))
    Surface(shape = RoundedCornerShape(8.dp), color = Color(0xCC0C1718), border = BorderStroke(1.dp, Color.White.copy(alpha = 0.09f))) {
        Text(
            controller.statsLine(state.stats),
            style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2), fontFeatureSettings = "tnum"),
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp), maxLines = 1,
        )
    }
    val f = state.format
    if (f != null && state.hasPicture) {
        Spacer(Modifier.height(6.dp))
        Text(
            "${f.width} × ${f.height} · ${f.codec.label} · ${state.stats.decoderName.ifBlank { "硬件解码" }}",
            style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFB8CAC8), fontFeatureSettings = "tnum"),
            modifier = Modifier.background(Color(0x990C1718), RoundedCornerShape(8.dp)).padding(horizontal = 8.dp, vertical = 4.dp),
            maxLines = 1, overflow = TextOverflow.Ellipsis,
        )
    }
}

/** Also follows a mouse that is connected or taken away during the session. */
@Composable
private fun physicalMouse(): Boolean {
    val context = LocalContext.current
    var there by remember { mutableStateOf(hasPhysicalMouse()) }
    DisposableEffect(context) {
        val devices = context.getSystemService(InputManager::class.java)
        val listener = object : InputManager.InputDeviceListener {
            override fun onInputDeviceAdded(id: Int) { there = hasPhysicalMouse() }
            override fun onInputDeviceRemoved(id: Int) { there = hasPhysicalMouse() }
            override fun onInputDeviceChanged(id: Int) { there = hasPhysicalMouse() }
        }
        devices?.registerInputDeviceListener(listener, Handler(Looper.getMainLooper()))
        there = hasPhysicalMouse()
        onDispose { devices?.unregisterInputDeviceListener(listener) }
    }
    return there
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
    // It goes with its last words.
    val last = remember { arrayOf("") }
    if (text != null) last[0] = text
    Panel(text != null, modifier) {
        Surface(shape = RoundedCornerShape(8.dp), color = Color(0xF00C1718), border = BorderStroke(1.dp, Color.White.copy(alpha = 0.10f))) {
            Text(last[0], style = MaterialTheme.typography.bodySmall.copy(color = Color(0xFFE9F3F2)), modifier = Modifier.padding(horizontal = 14.dp, vertical = 9.dp), textAlign = TextAlign.Center)
        }
    }
}

@Composable
private fun OverlayToolbar(controller: SessionUi, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    // While it fades away both are hidden, and it keeps the name it had.
    val last = remember { booleanArrayOf(false) }
    if (controller.keysVisible || controller.padVisible) last[0] = !controller.padVisible
    val keys = last[0]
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

private val HandleSize = 46.dp

/** Where the handle rests, and where a finger or the spring has it. Kept outside of it, because it goes away while a sheet is open. */
private class HandlePlace {
    var area by mutableStateOf(IntSize.Zero)
    var onLeft by mutableStateOf(true)
    var fractionY by mutableFloatStateOf(0.38f)
    /** Null at rest: then it stays at its edge, also when the phone is turned. */
    var moved by mutableStateOf<Offset?>(null)

    private fun Density.edge() = 12.dp.toPx()
    private fun Density.right() = (area.width - HandleSize.toPx() - edge()).coerceAtLeast(0f)
    private fun Density.bottom() = (area.height - HandleSize.toPx()).coerceAtLeast(0f)

    fun rest(density: Density): Offset = with(density) { Offset(if (onLeft) edge() else right(), bottom() * fractionY) }

    fun drag(density: Density, by: Offset) = with(density) {
        val to = (moved ?: rest(density)) + by
        moved = Offset(to.x.coerceIn(edge(), right().coerceAtLeast(edge())), to.y.coerceIn(0f, bottom()))
    }

    /** Takes the nearer edge. The handle itself follows with a spring. */
    fun drop(density: Density) = with(density) {
        val at = moved ?: return@with
        onLeft = at.x + HandleSize.toPx() / 2f < area.width / 2f
        fractionY = (at.y / bottom().coerceAtLeast(1f)).coerceIn(0.08f, 0.88f)
    }
}

/** A round handle that hugs either edge; drag it down the edge and it remembers that side for the session. */
@Composable
private fun SessionHandle(controller: SessionUi, place: HandlePlace) {
    val haptics = LocalHapticFeedback.current
    val hapticsEnabled = LocalHapticsEnabled.current
    val motion = LocalLumioMotion.current
    val scope = rememberCoroutineScope()
    DisposableEffect(place) { onDispose { place.moved = null } }
    Box(
        Modifier.size(HandleSize)
            .pointerInput(place, motion) {
                var home: Job? = null
                fun settle(dropped: Boolean) {
                    if (dropped) place.drop(this)
                    val from = place.moved ?: return
                    home = scope.launch {
                        animate(Offset.VectorConverter, from, place.rest(this@pointerInput), animationSpec = motion.settlePoint()) { at, _ -> place.moved = at }
                        place.moved = null
                    }
                }
                detectDragGestures(onDragStart = { home?.cancel() }, onDragEnd = { settle(true) }, onDragCancel = { settle(false) }) { _, amount -> place.drag(this, amount) }
            }
            .clip(CircleShape).clickable {
                if (hapticsEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                controller.sheetOpen = true
            },
        contentAlignment = Alignment.Center,
    ) {
        FloatingSurface(Modifier.size(HandleSize), shape = CircleShape) {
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
    Surface(
        modifier = Modifier.fillMaxWidth().heightIn(min = 76.dp).pressable(RoundedCornerShape(12.dp), spec.enabled, Role.Button, indication = null) {
            if (hapticsEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
            onClick()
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
private fun DockSheet(controller: SessionUi, state: ViewerState, canControl: Boolean, onDismiss: () -> Unit, onDisconnect: () -> Unit, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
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
private fun QualityDialog(controller: SessionUi, state: ViewerState, visible: Boolean) {
    val colors = LocalLumioColors.current
    val decides = state.controlling && !state.watching
    LumioDialog(visible && controller.qualityOpen, { controller.qualityOpen = false }) {
        var bitrate by remember { mutableIntStateOf(controller.bitrateNow) }
        var fps by remember { mutableIntStateOf(controller.fpsNow) }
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

@Composable
private fun OptionChip(label: String, selected: Boolean, modifier: Modifier = Modifier, onClick: () -> Unit) {
    val colors = LocalLumioColors.current
    Surface(modifier = modifier.pressable(RoundedCornerShape(8.dp), role = Role.Button, onClick = onClick),
        shape = RoundedCornerShape(8.dp), color = if (selected) colors.tealWash else colors.surfaceHigh,
        border = BorderStroke(1.dp, if (selected) colors.teal.copy(alpha = 0.55f) else colors.line),
    ) {
        Text(
            label, style = MaterialTheme.typography.bodySmall.copy(color = if (selected) colors.teal else colors.inkSoft, fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal),
            modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 10.dp),
            textAlign = TextAlign.Center,
        )
    }
}

/** On-screen keyboard for committed text (Chinese IME input arrives as a whole phrase) plus quick keys. */
@Composable
private fun KeyboardPanel(controller: SessionUi, open: Boolean, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    var text by rememberSaveable { mutableStateOf("") }
    val focus = remember { FocusRequester() }
    val keyboard = LocalSoftwareKeyboardController.current
    LaunchedEffect(open) {
        // Both go together, however the panel was closed.
        if (open) try { focus.requestFocus(); keyboard?.show() } catch (_: Exception) {} else keyboard?.hide()
    }
    Box(modifier.fillMaxWidth().imePadding().navigationBarsPadding().padding(horizontal = 8.dp, vertical = 6.dp), contentAlignment = Alignment.BottomCenter) {
        FloatingSurface(Modifier.widthIn(max = 560.dp).fillMaxWidth(), shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.fillMaxWidth().padding(14.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("键盘", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink), modifier = Modifier.weight(1f))
                    Text(
                        "收起", style = MaterialTheme.typography.bodySmall.copy(color = colors.teal, fontWeight = FontWeight.SemiBold),
                        modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable { controller.keyboardOpen = false }.padding(8.dp),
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
