package app.lumio.cast.ui

import android.os.SystemClock
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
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
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.DeleteOutline
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.KeyboardArrowUp
import androidx.compose.material.icons.rounded.Remove
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.DpSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.SessionUi
import app.lumio.cast.session.ControlKind
import app.lumio.cast.session.MacroAction
import app.lumio.cast.session.MacroStep
import app.lumio.cast.session.OverlayControl
import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.padPlacements
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.Vk
import app.lumio.core.PadButton
import app.lumio.core.PadState
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

// ---------------------------------------------------------------------------------------------
// Shared pad state. Every control owns its own slot; the snapshot sent to the host is the OR of
// all held buttons and the latest values of both sticks and triggers.
// ---------------------------------------------------------------------------------------------

private class PadInputs(private val controller: SessionUi, private val scope: CoroutineScope) {
    private val buttonMasks = mutableMapOf<Int, Int>()
    private var lx = 0f
    private var ly = 0f
    private var rx = 0f
    private var ry = 0f
    private var lt = 0f
    private var rt = 0f

    var buttons by mutableIntStateOf(0)
        private set

    // A game looks at its controller once per picture, so a shorter press than this could pass between two looks.
    private val pressedAt = mutableMapOf<Any, Long>()
    private val releases = mutableMapOf<Any, Job>()
    private var closed = false

    /** Runs [release] as soon as the press of [what] has lasted long enough to be seen. */
    private fun releaseLater(what: Any, release: () -> Unit) {
        val left = SHORTEST_PRESS_MS - (SystemClock.uptimeMillis() - (pressedAt[what] ?: 0))
        if (left <= 0) return release()
        releases[what] = scope.launch { delay(left); releases.remove(what); release() }
    }

    fun setButtons(id: Int, mask: Int) {
        releases.remove(id)?.cancel()
        val previous = buttonMasks[id] ?: 0
        if (previous == mask) return
        if (mask == 0) return releaseLater(id) { hold(id, 0) }
        // Also after sliding on the cross: the direction reached last must be seen as well.
        pressedAt[id] = SystemClock.uptimeMillis()
        hold(id, mask)
    }

    private fun hold(id: Int, mask: Int) {
        if (mask == 0) buttonMasks.remove(id) else buttonMasks[id] = mask
        buttons = buttonMasks.values.fold(0) { acc, part -> acc or part }
        push()
    }

    fun setStick(id: Int, kind: ControlKind, x: Float, y: Float) {
        if (kind == ControlKind.STICK_LEFT) { lx = x; ly = y } else { rx = x; ry = y }
        push()
    }

    fun setTrigger(kind: ControlKind, value: Float) {
        releases.remove(kind)?.cancel()
        if (value == 0f) return releaseLater(kind) { pull(kind, 0f) }
        if ((if (kind == ControlKind.TRIGGER_LEFT) lt else rt) == 0f) pressedAt[kind] = SystemClock.uptimeMillis()
        pull(kind, value)
    }

    private fun pull(kind: ControlKind, value: Float) {
        if (kind == ControlKind.TRIGGER_LEFT) lt = value else rt = value
        push()
    }

    fun push() {
        if (closed) return
        controller.sendPad(
            PadState(
                buttons = buttons,
                lt = (lt * 255f).roundToInt().coerceIn(0, 255),
                rt = (rt * 255f).roundToInt().coerceIn(0, 255),
                lx = (lx * 32767f).roundToInt().coerceIn(-32767, 32767),
                ly = (ly * 32767f).roundToInt().coerceIn(-32767, 32767),
                rx = (rx * 32767f).roundToInt().coerceIn(-32767, 32767),
                ry = (ry * 32767f).roundToInt().coerceIn(-32767, 32767),
            ),
        )
    }

    /** Lets go of everything and is deaf from then on: a finger may still rest on a control that is fading away. */
    fun close() {
        closed = true
        releases.values.forEach { it.cancel() }
        releases.clear()
        buttonMasks.clear()
        buttons = 0
        lx = 0f; ly = 0f; rx = 0f; ry = 0f; lt = 0f; rt = 0f
        controller.sendPad(PadState())
    }

    private companion object {
        const val SHORTEST_PRESS_MS = 40L
    }
}

private fun padBaseSize(kind: ControlKind): DpSize = when (kind) {
    ControlKind.STICK_LEFT, ControlKind.STICK_RIGHT -> DpSize(124.dp, 124.dp)
    ControlKind.DPAD -> DpSize(116.dp, 116.dp)
    ControlKind.TRIGGER_LEFT, ControlKind.TRIGGER_RIGHT -> DpSize(82.dp, 58.dp)
    else -> DpSize(56.dp, 56.dp)
}

/** The slider's middle is the look from before it had an effect, so saved layouts stay as they were. */
internal fun padAlpha(opacity: Float): Float =
    if (opacity <= 0.6f) opacity / 0.6f * 0.86f else 0.86f + (opacity - 0.6f) / 0.4f * 0.14f

private fun padLabel(control: OverlayControl): String = when (control.kind) {
    ControlKind.DPAD -> "方向键"
    else -> control.label.ifBlank { Vk.names[control.button] ?: "按键" }
}

/** The translucent, editable glass gamepad. When it is no longer [live] it only fades away. */
@Composable
fun GamepadOverlay(controller: SessionUi, modifier: Modifier = Modifier, live: Boolean = true) {
    if (controller.padLayout.controls.isEmpty()) return
    val colors = LocalLumioColors.current
    val density = LocalDensity.current
    val scope = rememberCoroutineScope()
    val inputs = remember(controller, live) { PadInputs(controller, scope) }
    DisposableEffect(inputs) { onDispose { if (live) inputs.close() } }

    BoxWithConstraints(modifier) {
        val editing = controller.padEditing
        val widthPx = with(density) { maxWidth.toPx() }
        val heightPx = with(density) { maxHeight.toPx() }
        val placements = padPlacements(controller.padLayout, maxWidth.value, maxHeight.value).associateBy { it.control.id }
        val controls = controller.padLayout.controls
            .filter { it.kind != ControlKind.KEYS && it.kind != ControlKind.MACRO }
            .sortedWith(compareBy<OverlayControl> { it.kind == ControlKind.DPAD || it.kind == ControlKind.PAD_BUTTON || it.kind == ControlKind.TRIGGER_LEFT || it.kind == ControlKind.TRIGGER_RIGHT }.thenBy { it.id })
        // While editing nothing reaches the picture; the controls above this stay movable, also with the panel open.
        if (editing) Box(Modifier.matchParentSize().absorbPointerInput())
        controls.forEach { control ->
            val placement = placements.getValue(control.id)
            val w = placement.width.dp
            val h = placement.height.dp
            val left = placement.left.dp
            val top = placement.top.dp
            val selected = editing && controller.editingPadId == control.id
            val editGestures = if (editing) {
                Modifier
                    .layoutEditGestures(controller, control.id, isPad = true, widthPx = widthPx, heightPx = heightPx,
                        onDrag = { controller.editingPadId = control.id }) {
                        controller.editingPadId = control.id
                        controller.layoutPanelOpen = true
                    }
                    .border(
                        width = if (selected) 1.5.dp else 1.dp,
                        color = if (selected) colors.teal else Color.White.copy(alpha = 0.42f),
                        shape = RoundedCornerShape(14.dp),
                    )
            } else Modifier
            Box(
                Modifier
                    .offset(x = left, y = top)
                    .size(w, h)
                    .then(editGestures),
                contentAlignment = Alignment.Center,
            ) {
                val look = Modifier.fillMaxSize().alpha(padAlpha(controller.padLayout.opacity))
                when (control.kind) {
                    ControlKind.STICK_LEFT, ControlKind.STICK_RIGHT -> StickControl(control, inputs, editing, selected, look)
                    ControlKind.DPAD -> DPadControl(control, inputs, editing, look)
                    ControlKind.TRIGGER_LEFT, ControlKind.TRIGGER_RIGHT -> TriggerControl(control, inputs, editing, selected, look)
                    else -> FaceButton(control, inputs, editing, selected, look)
                }
            }
        }
        if (editing && controller.layoutPanelOpen) {
            val selected = controls.firstOrNull { it.id == controller.editingPadId }
            if (selected != null) {
                PadEditPanel(controller, selected, Modifier.align(Alignment.BottomCenter))
            }
        } else if (editing) {
            // At the top in the middle, the only place without a control: at the bottom it lay over the right stick.
            LayoutEditorControls(controller, isPad = true, modifier = Modifier.align(Alignment.TopCenter).padding(start = 12.dp, end = 12.dp, top = if (this@BoxWithConstraints.maxHeight < 446.dp) 26.dp else 124.dp))
        }
    }
}

/** Saved keyboard shortcuts shown over the video. */
@Composable
fun KeysOverlay(controller: SessionUi, modifier: Modifier = Modifier) {
    if (controller.keyLayout.controls.isEmpty()) return
    val colors = LocalLumioColors.current
    val density = LocalDensity.current
    val editing = controller.keysEditing
    BoxWithConstraints(modifier) {
        val widthPx = with(density) { maxWidth.toPx() }
        val heightPx = with(density) { maxHeight.toPx() }
        val fit = (maxWidth.value / 600f).coerceIn(0.8f, 1f)
        // While editing nothing reaches the picture; the controls above this stay movable, also with the panel open.
        if (editing) Box(Modifier.matchParentSize().absorbPointerInput())
        controller.keyLayout.controls.forEach { control ->
            val label = control.label.ifBlank { if (control.kind == ControlKind.MACRO) "连招" else Vk.label(control.keys) }
            val w = (58.dp + (label.length.coerceAtMost(8) * 3.5f).dp + if (label.any { it.code > 127 }) 16.dp else 0.dp) * control.scale * fit
            val h = 44.dp * control.scale * fit
            val left = (maxWidth * control.x - w / 2).coerceIn(4.dp, (maxWidth - w - 4.dp).coerceAtLeast(4.dp))
            val top = (maxHeight * control.y - h / 2).coerceIn(4.dp, (maxHeight - h - 4.dp).coerceAtLeast(4.dp))
            val selected = editing && controller.editingKeyId == control.id
            val editGestures = if (editing) {
                Modifier
                    .layoutEditGestures(controller, control.id, isPad = false, widthPx = widthPx, heightPx = heightPx,
                        onDrag = { controller.editingKeyId = control.id }) {
                        controller.editingKeyId = control.id
                        controller.layoutPanelOpen = true
                    }
                    .border(
                        width = if (selected) 1.5.dp else 1.dp,
                        color = if (selected) colors.teal else Color.White.copy(alpha = 0.42f),
                        shape = RoundedCornerShape(10.dp),
                    )
            } else Modifier
            Box(Modifier.offset(x = left, y = top).size(w, h).then(editGestures), contentAlignment = Alignment.Center) {
                KeyCap(controller, control, label, editing, Modifier.fillMaxSize())
            }
        }
        if (editing && !controller.layoutPanelOpen) LayoutEditorControls(controller, isPad = false, modifier = Modifier.align(Alignment.BottomCenter).padding(horizontal = 12.dp))
        if (editing && controller.layoutPanelOpen) {
            val selected = controller.keyLayout.controls.firstOrNull { it.id == controller.editingKeyId }
            if (selected != null) KeyEditPanel(controller, selected, Modifier.align(Alignment.BottomCenter))
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Controls
// ---------------------------------------------------------------------------------------------

@Composable
private fun StickControl(control: OverlayControl, inputs: PadInputs, editing: Boolean, selected: Boolean, modifier: Modifier) {
    val colors = LocalLumioColors.current
    val haptics = LocalHapticFeedback.current
    val hapticEnabled = LocalHapticsEnabled.current
    var knobX by remember(control.id) { mutableFloatStateOf(0f) }
    var knobY by remember(control.id) { mutableFloatStateOf(0f) }
    var held by remember(control.id) { mutableStateOf(false) }
    val active = held
    val baseColor = Color(0xFF132A2C).copy(alpha = if (editing) 0.86f else 0.68f)
    val accent = if (selected) colors.teal else Color.White
    Canvas(
        modifier
            .then(
                if (editing) Modifier else Modifier.pointerInput(control.id, inputs) {
                    awaitEachGesture {
                        val down = awaitFirstDown(requireUnconsumed = false)
                        down.consume()
                        val maxR = (size.width / 2f - 24.dp.toPx()).coerceAtLeast(8f)
                        val c = Offset(size.width / 2f, size.height / 2f)
                        try {
                            fun apply(p: Offset) {
                                val d = p - c
                                val len = d.getDistance()
                                val clamped = if (len > maxR) d * (maxR / len) else d
                                knobX = clamped.x / maxR
                                knobY = clamped.y / maxR
                                // On the screen down is positive, on a stick up is.
                                inputs.setStick(control.id, control.kind, knobX, -knobY)
                            }
                            held = true
                            if (hapticEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                            apply(down.position)
                            while (true) {
                                val event = awaitPointerEvent()
                                val change = event.changes.firstOrNull { it.id == down.id } ?: break
                                if (!change.pressed) break
                                change.consume()
                                apply(change.position)
                            }
                        } finally {
                            held = false
                            knobX = 0f; knobY = 0f
                            inputs.setStick(control.id, control.kind, 0f, 0f)
                        }
                    }
                },
            ),
    ) {
        val radius = size.minDimension / 2f
        val c = Offset(size.width / 2f, size.height / 2f)
        drawCircle(baseColor, radius - 1.dp.toPx(), c)
        drawCircle(accent.copy(alpha = if (active) 0.72f else 0.36f), radius - 3.dp.toPx(), c, style = Stroke(1.2.dp.toPx()))
        // Inner travel guide: a faint dotted-feeling ring made from four short arcs.
        val guideR = radius * 0.58f
        for (i in 0 until 4) {
            val start = i * 90f + 8f
            drawArc(Color.White.copy(alpha = 0.18f), start, 74f, false, Offset(c.x - guideR, c.y - guideR), Size(guideR * 2, guideR * 2), style = Stroke(1.dp.toPx(), cap = StrokeCap.Round))
        }
        val maxR = (radius - 24.dp.toPx()).coerceAtLeast(8f)
        val kc = Offset(c.x + knobX * maxR, c.y + knobY * maxR)
        val knobR = 25.dp.toPx()
        drawCircle(Color.Black.copy(alpha = 0.28f), knobR + 1.dp.toPx(), kc + Offset(0f, 1.5.dp.toPx()))
        drawCircle(if (active) colors.teal else Color(0xFFDCEBE8).copy(alpha = 0.92f), knobR, kc)
        drawCircle(Color.White.copy(alpha = if (active) 0.72f else 0.46f), knobR - 4.dp.toPx(), kc, style = Stroke(1.dp.toPx()))
        drawCircle(if (active) colors.onTeal else Color(0xFF2F4A48).copy(alpha = 0.55f), 3.dp.toPx(), kc)
        // Direction nubs around the outer ring hint at the two axes.
        for (i in 0 until 4) {
            val angle = i * 90f
            drawArc(Color.White.copy(alpha = 0.22f), angle + 4f, 12f, false, Offset(c.x - radius + 7.dp.toPx(), c.y - radius + 7.dp.toPx()), Size((radius - 7.dp.toPx()) * 2, (radius - 7.dp.toPx()) * 2), style = Stroke(2.dp.toPx(), cap = StrokeCap.Round))
        }
    }
}

@Composable
private fun DPadControl(control: OverlayControl, inputs: PadInputs, editing: Boolean, modifier: Modifier) {
    var mask by remember(control.id) { mutableIntStateOf(0) }
    val haptics = LocalHapticFeedback.current
    val hapticEnabled = LocalHapticsEnabled.current
    val baseColor = Color(0xFF13292B).copy(alpha = if (editing) 0.88f else 0.72f)
    val activeColor = LocalLumioColors.current.teal
    Canvas(
        modifier
            .then(
                if (editing) Modifier else Modifier.pointerInput(control.id, inputs) {
                    awaitEachGesture {
                        val down = awaitFirstDown(requireUnconsumed = false)
                        down.consume()
                        val c = Offset(size.width / 2f, size.height / 2f)
                        val r = minOf(size.width, size.height) / 2f
                        fun maskAt(p: Offset): Int {
                            val dx = p.x - c.x
                            val dy = p.y - c.y
                            if (dx * dx + dy * dy > r * r || (abs(dx) < r * 0.2f && abs(dy) < r * 0.2f)) return 0
                            var m = 0
                            if (dx < -r * 0.24f) m = m or PadButton.LEFT
                            if (dx > r * 0.24f) m = m or PadButton.RIGHT
                            if (dy < -r * 0.24f) m = m or PadButton.UP
                            if (dy > r * 0.24f) m = m or PadButton.DOWN
                            return m
                        }
                        var lastMask = 0
                        fun apply(p: Offset) {
                            val m = maskAt(p)
                            if (m == lastMask) return
                            lastMask = m
                            mask = m
                            inputs.setButtons(control.id, m)
                            if (m != 0 && hapticEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                        }
                        try {
                            // A finger that taps without moving sends nothing after this.
                            apply(down.position)
                            while (true) {
                                val event = awaitPointerEvent()
                                val change = event.changes.firstOrNull { it.id == down.id } ?: break
                                if (!change.pressed) break
                                change.consume()
                                apply(change.position)
                            }
                        } finally {
                            mask = 0
                            inputs.setButtons(control.id, 0)
                        }
                    }
                },
            ),
    ) {
        val r = size.minDimension / 2f
        val c = Offset(size.width / 2f, size.height / 2f)
        val arm = r * 0.40f
        val corner = CornerRadius(arm * 0.55f, arm * 0.55f)
        // Soft shadow, then the plus-shaped dish.
        drawRoundRect(Color.Black.copy(alpha = 0.22f), Offset(c.x - r + 1.dp.toPx(), c.y - arm + 2.dp.toPx()), Size(r * 2, arm * 2), corner)
        drawRoundRect(Color.Black.copy(alpha = 0.22f), Offset(c.x - arm + 1.dp.toPx(), c.y - r + 2.dp.toPx()), Size(arm * 2, r * 2), corner)
        drawRoundRect(baseColor, Offset(c.x - r, c.y - arm), Size(r * 2, arm * 2), corner)
        drawRoundRect(baseColor, Offset(c.x - arm, c.y - r), Size(arm * 2, r * 2), corner)
        // The pressed quadrants light up in teal so the finger gets immediate visual acknowledgement.
        val left = mask and PadButton.LEFT != 0
        val right = mask and PadButton.RIGHT != 0
        val up = mask and PadButton.UP != 0
        val down = mask and PadButton.DOWN != 0
        if (left) drawRoundRect(activeColor.copy(alpha = 0.78f), Offset(c.x - r + 3.dp.toPx(), c.y - arm + 3.dp.toPx()), Size(r - arm * 0.8f, arm * 2 - 6.dp.toPx()), corner)
        if (right) drawRoundRect(activeColor.copy(alpha = 0.78f), Offset(c.x + arm * 0.8f, c.y - arm + 3.dp.toPx()), Size(r - arm * 0.8f - 3.dp.toPx(), arm * 2 - 6.dp.toPx()), corner)
        if (up) drawRoundRect(activeColor.copy(alpha = 0.78f), Offset(c.x - arm + 3.dp.toPx(), c.y - r + 3.dp.toPx()), Size(arm * 2 - 6.dp.toPx(), r - arm * 0.8f), corner)
        if (down) drawRoundRect(activeColor.copy(alpha = 0.78f), Offset(c.x - arm + 3.dp.toPx(), c.y + arm * 0.8f), Size(arm * 2 - 6.dp.toPx(), r - arm * 0.8f - 3.dp.toPx()), corner)
        drawCircle(baseColor.copy(alpha = 0.92f), arm * 0.76f, c)
        drawCircle(Color.White.copy(alpha = 0.12f), arm * 0.76f, c, style = Stroke(1.dp.toPx()))
        // Arrow heads.
        val arrowColor = Color.White.copy(alpha = 0.82f)
        val s = r * 0.13f
        fun triangle(points: List<Offset>, on: Boolean, color: Color) {
            val path = Path().apply {
                moveTo(points[0].x, points[0].y)
                for (i in 1 until points.size) lineTo(points[i].x, points[i].y)
                close()
            }
            drawPath(path, color)
        }
        triangle(listOf(Offset(c.x, c.y - r * 0.80f), Offset(c.x - s, c.y - r * 0.56f), Offset(c.x + s, c.y - r * 0.56f)), up, if (up) Color(0xFF04211F) else arrowColor)
        triangle(listOf(Offset(c.x, c.y + r * 0.80f), Offset(c.x - s, c.y + r * 0.56f), Offset(c.x + s, c.y + r * 0.56f)), down, if (down) Color(0xFF04211F) else arrowColor)
        triangle(listOf(Offset(c.x - r * 0.80f, c.y), Offset(c.x - r * 0.56f, c.y - s), Offset(c.x - r * 0.56f, c.y + s)), left, if (left) Color(0xFF04211F) else arrowColor)
        triangle(listOf(Offset(c.x + r * 0.80f, c.y), Offset(c.x + r * 0.56f, c.y - s), Offset(c.x + r * 0.56f, c.y + s)), right, if (right) Color(0xFF04211F) else arrowColor)
    }
}

@Composable
private fun FaceButton(control: OverlayControl, inputs: PadInputs, editing: Boolean, selected: Boolean, modifier: Modifier) {
    val colors = LocalLumioColors.current
    val haptics = LocalHapticFeedback.current
    val hapticEnabled = LocalHapticsEnabled.current
    var pressed by remember(control.id) { mutableStateOf(false) }
    val label = padLabel(control)
    val bit = control.button
    val bg = if (pressed) colors.teal else Color(0xFF173032).copy(alpha = if (editing) 0.92f else 0.76f)
    val fg = if (pressed) colors.onTeal else Color(0xFFF2FAF9)
    val border = if (pressed || selected) colors.teal.copy(alpha = if (pressed) 1f else 0.8f) else Color.White.copy(alpha = 0.34f)
    val shape = CircleShape
    Box(
        modifier
            .graphicsLayer { val k = if (pressed) 0.93f else 1f; scaleX = k; scaleY = k }
            .clip(shape)
            .background(bg)
            .border(1.2.dp, border, shape)
            .then(
                if (editing || bit == 0) Modifier else Modifier.pointerInput(control.id, bit, inputs) {
                    awaitEachGesture {
                        val down = awaitFirstDown(requireUnconsumed = false)
                        down.consume()
                        try {
                            pressed = true
                            inputs.setButtons(control.id, bit)
                            if (hapticEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                            while (true) {
                                val event = awaitPointerEvent()
                                val change = event.changes.firstOrNull { it.id == down.id } ?: break
                                if (!change.pressed) break
                                change.consume()
                            }
                        } finally {
                            pressed = false
                            inputs.setButtons(control.id, 0)
                        }
                    }
                },
            ),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text = label,
            color = fg,
            fontSize = when {
                label.length <= 1 -> 20.sp
                label.length <= 3 -> 12.sp
                else -> 10.sp
            },
            lineHeight = 14.sp,
            fontWeight = FontWeight.SemiBold,
            textAlign = TextAlign.Center,
            maxLines = 2,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

@Composable
private fun TriggerControl(control: OverlayControl, inputs: PadInputs, editing: Boolean, selected: Boolean, modifier: Modifier) {
    val colors = LocalLumioColors.current
    val haptics = LocalHapticFeedback.current
    val hapticEnabled = LocalHapticsEnabled.current
    var value by remember(control.id) { mutableFloatStateOf(0f) }
    val active = value > 0.01f
    val shape = RoundedCornerShape(10.dp)
    val bg = if (editing) Color(0xFF173032).copy(alpha = 0.94f) else Color(0xFF173032).copy(alpha = 0.78f)
    val border = if (active || selected) colors.teal else Color.White.copy(alpha = 0.34f)
    Box(
        modifier
            .clip(shape)
            .background(bg)
            .border(1.2.dp, border, shape)
            .then(
                if (editing) Modifier else Modifier.pointerInput(control.id, inputs) {
                    awaitEachGesture {
                        val down = awaitFirstDown(requireUnconsumed = false)
                        down.consume()
                        val h = size.height.toFloat().coerceAtLeast(1f)
                        // Fully pulled from the middle upwards, so that a tap on the name is a whole shot; less towards the lower edge.
                        fun level(p: Offset) = (2f - 2f * p.y / h).coerceIn(0.15f, 1f)
                        var last = 0f
                        fun apply(p: Offset) {
                            val v = level(p)
                            if (v != last) { last = v; value = v; inputs.setTrigger(control.kind, v) }
                        }
                        try {
                            if (hapticEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                            apply(down.position)
                            while (true) {
                                val event = awaitPointerEvent()
                                val change = event.changes.firstOrNull { it.id == down.id } ?: break
                                if (!change.pressed) break
                                change.consume()
                                apply(change.position)
                            }
                        } finally {
                            value = 0f
                            inputs.setTrigger(control.kind, 0f)
                        }
                    }
                },
            ),
        contentAlignment = Alignment.Center,
    ) {
        Canvas(Modifier.fillMaxSize()) {
            val pad = 5.dp.toPx()
            val fillH = (size.height - pad * 2) * value
            if (fillH > 0f) {
                drawRoundRect(colors.teal.copy(alpha = 0.75f), Offset(pad, size.height - pad - fillH), Size(size.width - pad * 2, fillH), CornerRadius(7.dp.toPx(), 7.dp.toPx()))
            }
        }
        Text(
            padLabel(control),
            color = if (value > 0.55f) colors.onTeal else Color(0xFFEAF4F2),
            fontSize = if (padLabel(control).length <= 2) 14.sp else 11.sp,
            fontWeight = FontWeight.SemiBold,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.padding(horizontal = 4.dp),
        )
    }
}

@Composable
private fun KeyCap(controller: SessionUi, control: OverlayControl, label: String, editing: Boolean, modifier: Modifier) {
    val colors = LocalLumioColors.current
    val haptics = LocalHapticFeedback.current
    val hapticEnabled = LocalHapticsEnabled.current
    val press = rememberPress()
    val pressed = press.held
    val running = control.kind == ControlKind.MACRO && controller.runningMacroId == control.id
    val shape = RoundedCornerShape(10.dp)
    val bg = if (pressed || running) colors.teal else Color(0xFF173032).copy(alpha = if (editing) 0.94f else 0.78f)
    val fg = if (pressed || running) colors.onTeal else Color(0xFFF2FAF9)
    val canTap = control.keys.isNotEmpty() || (control.kind == ControlKind.MACRO && control.macro.isNotEmpty())
    Box(
        modifier
            .then(
                if (editing || !canTap) Modifier else Modifier.clickable(remember { MutableInteractionSource() }, null) {
                    if (hapticEnabled) haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                    if (control.kind == ControlKind.MACRO) controller.toggleMacro(control) else controller.sendChord(control.keys)
                }.pressInput(press),
            )
            .pressLayer(press, shape)
            .background(bg)
            .border(1.2.dp, if (pressed || running) colors.teal else Color.White.copy(alpha = 0.34f), shape),
        contentAlignment = Alignment.Center,
    ) {
        Text(if (running) "■ $label" else label, color = fg, fontSize = if (label.length <= 4) 13.sp else 11.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(horizontal = 5.dp))
    }
}

// ---------------------------------------------------------------------------------------------
// Editing
// ---------------------------------------------------------------------------------------------

private fun layoutOf(controller: SessionUi, isPad: Boolean): OverlayLayout =
    if (isPad) controller.padLayout else controller.keyLayout

private fun saveLayout(controller: SessionUi, isPad: Boolean, layout: OverlayLayout) {
    if (isPad) controller.savePad(layout) else controller.saveKeys(layout)
}

private fun updateLayout(controller: SessionUi, isPad: Boolean, id: Int, x: Float, y: Float) {
    val layout = layoutOf(controller, isPad)
    val existing = layout.controls.firstOrNull { it.id == id } ?: return
    val moved = existing.copy(x = x.coerceIn(0.02f, 0.98f), y = y.coerceIn(0.03f, 0.97f))
    val next = layout.with(moved)
    if (isPad) controller.padLayout = next else controller.keyLayout = next
}

/** Tap to open the inspector, drag to move. Width and height are the whole overlay in pixels. */
private fun Modifier.layoutEditGestures(
    controller: SessionUi,
    id: Int,
    isPad: Boolean,
    widthPx: Float,
    heightPx: Float,
    onDrag: () -> Unit,
    onSelect: () -> Unit,
): Modifier {
    val safeW = widthPx.coerceAtLeast(1f)
    val safeH = heightPx.coerceAtLeast(1f)
    return this
        .pointerInput(id, isPad, safeW, safeH) {
            detectTapGestures(onTap = { onSelect() })
        }
        .pointerInput(id, isPad, safeW, safeH) {
            var startX = 0f
            var startY = 0f
            var total = Offset.Zero
            detectDragGestures(
                onDragStart = {
                    onDrag()
                    val current = layoutOf(controller, isPad).controls.firstOrNull { it.id == id }
                    startX = current?.x ?: 0.5f
                    startY = current?.y ?: 0.5f
                    total = Offset.Zero
                },
                onDrag = { change, amount ->
                    change.consume()
                    total += amount
                    updateLayout(controller, isPad, id, startX + total.x / safeW, startY + total.y / safeH)
                },
                onDragEnd = { saveLayout(controller, isPad, layoutOf(controller, isPad)) },
                onDragCancel = { saveLayout(controller, isPad, layoutOf(controller, isPad)) },
            )
        }
}

private fun Modifier.absorbPointerInput(): Modifier = pointerInput(Unit) {
    awaitPointerEventScope {
        while (true) {
            val event = awaitPointerEvent()
            event.changes.forEach { it.consume() }
        }
    }
}

@Composable
private fun PadEditPanel(controller: SessionUi, control: OverlayControl, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    val title = padLabel(control)
    FloatingSurface(
        modifier = modifier
            .widthIn(max = 440.dp)
            .fillMaxWidth()
            .padding(horizontal = 12.dp)
            .navigationBarsPadding()
            .padding(bottom = 12.dp),
    ) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("调整“$title”", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink), maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text("直接在屏幕上拖动它，或用下面的滑杆调大小与浓淡", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft))
                }
                Spacer(Modifier.width(8.dp))
                LumioButton("完成", { controller.layoutPanelOpen = false; controller.editingPadId = null }, compact = true)
            }
            Spacer(Modifier.height(6.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("大小", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft), modifier = Modifier.width(42.dp))
                IconButtonTile(Icons.Rounded.Remove, "缩小") {
                    val s = (control.scale - 0.1f).coerceIn(0.5f, 2.5f)
                    controller.savePad(controller.padLayout.with(control.copy(scale = s)))
                }
                Slider(
                    value = control.scale,
                    onValueChange = { v -> controller.padLayout = controller.padLayout.with(control.copy(scale = v.coerceIn(0.5f, 2.5f))) },
                    onValueChangeFinished = { controller.savePad(controller.padLayout) },
                    valueRange = 0.5f..2.5f,
                    modifier = Modifier.weight(1f).padding(horizontal = 6.dp),
                )
                IconButtonTile(Icons.Rounded.Add, "放大") {
                    val s = (control.scale + 0.1f).coerceIn(0.5f, 2.5f)
                    controller.padLayout = controller.padLayout.with(control.copy(scale = s))
                    controller.savePad(controller.padLayout)
                }
                Spacer(Modifier.width(4.dp))
                Text("${((control.scale * 10).roundToInt() / 10f)}×", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.width(34.dp), textAlign = TextAlign.End)
            }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("浓淡", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft), modifier = Modifier.width(42.dp))
                Slider(
                    value = controller.padLayout.opacity,
                    onValueChange = { v -> controller.padLayout = controller.padLayout.copy(opacity = v.coerceIn(0.15f, 1f)) },
                    onValueChangeFinished = { controller.savePad(controller.padLayout) },
                    valueRange = 0.15f..1f,
                    modifier = Modifier.weight(1f),
                )
                Spacer(Modifier.width(8.dp))
                Text("${(controller.padLayout.opacity * 100).roundToInt()}%", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.width(42.dp), textAlign = TextAlign.End)
            }
            Text("手柄布局会在每次调整后自动保存到这台设备。", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkFaint))
        }
    }
}

/** Controls shown under an editable layout: add shortcuts/macros, import text, share text. */
@Composable
private fun LayoutEditorControls(controller: SessionUi, isPad: Boolean, modifier: Modifier = Modifier) {
    val context = LocalContext.current
    FloatingSurface(modifier = modifier.navigationBarsPadding().padding(bottom = 12.dp).clip(RoundedCornerShape(14.dp))) {
        Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (!isPad) {
                Row(Modifier.widthIn(max = 440.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    LumioButton("添加快捷键", {
                        if (controller.keyLayout.controls.size < 60) {
                            val next = controller.keyLayout.plus { id ->
                                OverlayControl(id = id, kind = ControlKind.KEYS, label = "F2", x = 0.5f, y = 0.55f, keys = listOf(Vk.F1 + 1))
                            }
                            controller.saveKeys(next)
                            controller.editingKeyId = next.controls.last().id
                            controller.layoutPanelOpen = true
                        } else controller.notice = "快捷键最多放 60 个。"
                    }, compact = true, modifier = Modifier.weight(1f))
                    LumioButton("添加连招", {
                        if (controller.keyLayout.controls.size < 60) {
                            val demo = listOf(
                                MacroStep(MacroAction.TAP, 'A'.code), MacroStep(MacroAction.PAUSE, ms = 180),
                                MacroStep(MacroAction.TAP, 'B'.code), MacroStep(MacroAction.PAUSE, ms = 180),
                                MacroStep(MacroAction.TAP, 'A'.code),
                            )
                            val next = controller.keyLayout.plus { id ->
                                OverlayControl(id = id, kind = ControlKind.MACRO, label = "连招", x = 0.5f, y = 0.55f, macro = demo)
                            }
                            controller.saveKeys(next)
                            controller.editingKeyId = next.controls.last().id
                            controller.layoutPanelOpen = true
                        } else controller.notice = "快捷键最多放 60 个。"
                    }, primary = false, compact = true, modifier = Modifier.weight(1f))
                }
            }
            Row(Modifier.widthIn(max = 440.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                LumioButton("从剪贴板导入", { importLayoutFromClipboard(context, controller) }, primary = false, compact = true, modifier = Modifier.weight(1f))
                LumioButton("分享布局", { shareLayoutToClipboard(context, controller, if (isPad) controller.padLayout else controller.keyLayout) }, primary = false, compact = true, modifier = Modifier.weight(1f))
            }
        }
    }
}

private fun importLayoutFromClipboard(context: Context, controller: SessionUi) {
    val clipboard = try { context.getSystemService(ClipboardManager::class.java) } catch (_: Exception) { null }
    val text = try {
        val clip = clipboard?.primaryClip
        if (clip == null || clip.itemCount == 0) null else clip.getItemAt(0).coerceToText(context)?.toString()
    } catch (_: Exception) { null }
    if (text.isNullOrBlank()) {
        controller.notice = "剪贴板里没有可导入的布局文本。"
        return
    }
    val imported = OverlayLayout.parse(text)
    if (imported == null) {
        controller.notice = "无法导入：内容不是有效的布局分享文本。"
        return
    }
    val hasKeys = imported.controls.any { it.kind == ControlKind.KEYS || it.kind == ControlKind.MACRO }
    val hasPad = imported.controls.any { it.kind != ControlKind.KEYS && it.kind != ControlKind.MACRO }
    if (hasKeys && hasPad) {
        controller.notice = "这份文本混有手柄和快捷键控件，无法作为一套布局导入。"
        return
    }
    if (hasPad) {
        controller.savePad(imported)
        controller.padVisible = true
    } else {
        controller.saveKeys(imported)
        controller.keysVisible = true
    }
    controller.keysEditing = false
    controller.padEditing = false
    controller.editingKeyId = null
    controller.editingPadId = null
    controller.layoutPanelOpen = false
    controller.notice = if (hasPad) "已导入手柄布局，可在「编辑布局」里调整。" else "已导入快捷键布局，可直接轻点使用。"
}

private fun shareLayoutToClipboard(context: Context, controller: SessionUi, layout: OverlayLayout) {
    if (layout.controls.isEmpty()) {
        controller.notice = "布局是空的，先添加一个控件再分享。"
        return
    }
    val clipboard = try { context.getSystemService(ClipboardManager::class.java) } catch (_: Exception) { null }
    if (clipboard == null) {
        controller.notice = "这台设备暂时无法写入剪贴板。"
        return
    }
    try {
        clipboard.setPrimaryClip(ClipData.newPlainText("Lumio 布局", layout.share()))
        controller.notice = "已复制布局文本，可以粘贴分享。"
    } catch (_: Exception) {
        controller.notice = "没有复制成功，请再试一次。"
    }
}

@Composable
private fun IconButtonTile(
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    description: String,
    enabled: Boolean = true,
    size: Dp = 40.dp,
    onClick: () -> Unit,
) {
    val colors = LocalLumioColors.current
    Box(
        Modifier.size(size).alpha(if (enabled) 1f else 0.35f).clip(RoundedCornerShape(8.dp)).background(colors.surfaceHigh)
            .border(1.dp, colors.line, RoundedCornerShape(8.dp)).clickable(enabled = enabled, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) { Icon(icon, description, tint = colors.ink, modifier = Modifier.size(18.dp)) }
}

@Composable
private fun KeyEditPanel(controller: SessionUi, control: OverlayControl, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    var picking by remember(control.id) { mutableStateOf(false) }
    if (control.kind == ControlKind.MACRO) {
        MacroEditPanel(controller, control, modifier)
        return
    }
    FloatingSurface(
        modifier = modifier
            .widthIn(max = 500.dp)
            .fillMaxWidth()
            .padding(horizontal = 12.dp)
            .navigationBarsPadding()
            .imePadding()
            .padding(bottom = 12.dp),
    ) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("编辑快捷键", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                    Text("组合 ${Vk.label(control.keys).ifBlank { "未设置" }} · 拖动键帽可以换位置", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft), maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
                Spacer(Modifier.width(8.dp))
                IconButtonTile(Icons.Rounded.DeleteOutline, "删除这个快捷键") {
                    controller.saveKeys(controller.keyLayout.without(control.id))
                    controller.layoutPanelOpen = false
                    controller.editingKeyId = null
                }
                Spacer(Modifier.width(6.dp))
                LumioButton("完成", { controller.layoutPanelOpen = false; controller.editingKeyId = null }, compact = true)
            }
            Spacer(Modifier.height(8.dp))
            OutlinedTextField(
                value = control.label,
                onValueChange = { v ->
                    controller.keyLayout = controller.keyLayout.with(control.copy(label = v.take(12)))
                },
                label = { Text("键帽上显示的名称") },
                singleLine = true,
                keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.None),
                modifier = Modifier.fillMaxWidth(),
            )
            Spacer(Modifier.height(8.dp))
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                LumioButton("选择按键…", { picking = true }, compact = true, modifier = Modifier.weight(1f))
                LumioButton("保存", { controller.saveKeys(controller.keyLayout); controller.layoutPanelOpen = false }, primary = false, compact = true, modifier = Modifier.weight(0.6f))
            }
            Text("支持 Ctrl、Shift、Alt 与字母、数字、功能键等组合，最多 4 个键。", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkFaint), modifier = Modifier.padding(top = 6.dp))
        }
    }
    if (picking) {
        KeyPickerDialog(
            initial = control.keys,
            onDismiss = { picking = false },
            onPicked = { keys ->
                picking = false
                val updated = control.copy(keys = keys, label = Vk.label(keys))
                controller.saveKeys(controller.keyLayout.with(updated).copy(opacity = controller.keyLayout.opacity))
            },
        )
    }
}

private fun macroActionLabel(action: MacroAction): String = when (action) {
    MacroAction.DOWN -> "按下"
    MacroAction.UP -> "抬起"
    MacroAction.TAP -> "点按"
    MacroAction.PAUSE -> "等待"
}

/** A change is applied only when the whole macro is still valid: at most 64 steps and 10 seconds. */
private fun updateMacroSteps(controller: SessionUi, controlId: Int, steps: List<MacroStep>): Boolean {
    val live = controller.keyLayout.controls.firstOrNull { it.id == controlId } ?: return false
    if (!OverlayLayout.validMacro(steps)) {
        controller.notice = when {
            steps.size > OverlayLayout.MAX_MACRO_STEPS -> "连招最多 64 步，不能再加了。"
            steps.none { it.action != MacroAction.PAUSE } -> "连招里至少要保留一个按键步骤。"
            OverlayLayout.macroDurationMs(steps) > OverlayLayout.MAX_MACRO_MS -> "连招最长 10 秒，不能再增加等待时间了。"
            else -> "这个步骤无法加入连招，请检查按键与时长。"
        }
        return false
    }
    controller.saveKeys(controller.keyLayout.with(live.copy(macro = steps)))
    return true
}

@Composable
private fun MacroEditPanel(controller: SessionUi, control: OverlayControl, modifier: Modifier = Modifier) {
    val colors = LocalLumioColors.current
    var addingAction by remember(control.id) { mutableStateOf<MacroAction?>(null) }
    var editingIndex by remember(control.id) { mutableStateOf<Int?>(null) }
    val steps = control.macro
    val duration = OverlayLayout.macroDurationMs(steps)
    FloatingSurface(
        modifier = modifier
            .widthIn(max = 500.dp)
            .fillMaxWidth()
            .padding(horizontal = 12.dp)
            .navigationBarsPadding()
            .imePadding()
            .padding(bottom = 12.dp),
    ) {
        Column(
            Modifier
                .heightIn(max = 520.dp)
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 12.dp),
        ) {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("编辑连招", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                    Text("${steps.size} / ${OverlayLayout.MAX_MACRO_STEPS} 步 · 共 $duration / ${OverlayLayout.MAX_MACRO_MS} 毫秒", style = MaterialTheme.typography.bodySmall.copy(color = colors.inkSoft))
                }
                IconButtonTile(Icons.Rounded.DeleteOutline, "删除这个连招", onClick = {
                    controller.saveKeys(controller.keyLayout.without(control.id))
                    controller.layoutPanelOpen = false
                    controller.editingKeyId = null
                }, size = 32.dp)
                Spacer(Modifier.width(6.dp))
                LumioButton("保存", {
                    controller.saveKeys(controller.keyLayout)
                    controller.layoutPanelOpen = false
                    controller.editingKeyId = null
                }, compact = true)
            }
            Spacer(Modifier.height(8.dp))
            OutlinedTextField(
                value = control.label,
                onValueChange = { v -> controller.keyLayout = controller.keyLayout.with(control.copy(label = v.take(12))) },
                label = { Text("键帽上显示的名称") },
                singleLine = true,
                keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.None),
                modifier = Modifier.fillMaxWidth(),
            )
            Spacer(Modifier.height(8.dp))
            Column(verticalArrangement = Arrangement.spacedBy(5.dp)) {
                steps.forEachIndexed { index, step ->
                    Row(
                        Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(colors.surfaceHigh)
                            .border(1.dp, colors.line, RoundedCornerShape(8.dp)).padding(horizontal = 8.dp, vertical = 3.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        if (step.action == MacroAction.PAUSE) {
                            Row(Modifier.weight(1f), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                                Text("等待", style = MaterialTheme.typography.bodyMedium.copy(color = colors.ink))
                                IconButtonTile(Icons.Rounded.Remove, "第 ${index + 1} 步减少 100 毫秒", onClick = {
                                    val next = steps.toMutableList()
                                    next[index] = step.copy(ms = (step.ms - 100).coerceAtLeast(50))
                                    updateMacroSteps(controller, control.id, next)
                                }, enabled = step.ms > 50, size = 32.dp)
                                Text("${step.ms} 毫秒", style = MaterialTheme.typography.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.SemiBold), textAlign = TextAlign.Center, modifier = Modifier.weight(1f))
                                IconButtonTile(Icons.Rounded.Add, "第 ${index + 1} 步增加 100 毫秒", onClick = {
                                    val next = steps.toMutableList()
                                    next[index] = step.copy(ms = (step.ms + 100).coerceAtMost(OverlayLayout.MAX_MACRO_MS))
                                    updateMacroSteps(controller, control.id, next)
                                }, enabled = step.ms < OverlayLayout.MAX_MACRO_MS, size = 32.dp)
                            }
                        } else {
                            Row(
                                Modifier.weight(1f).clip(RoundedCornerShape(6.dp)).clickable { editingIndex = index }.padding(horizontal = 4.dp, vertical = 7.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Text(macroActionLabel(step.action), style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft))
                                Text(Vk.names[step.key] ?: "?", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
                            }
                        }
                        IconButtonTile(Icons.Rounded.KeyboardArrowUp, "上移第 ${index + 1} 步", onClick = {
                            if (index > 0) {
                                val next = steps.toMutableList()
                                val above = next[index - 1]
                                next[index - 1] = next[index]
                                next[index] = above
                                updateMacroSteps(controller, control.id, next)
                            }
                        }, enabled = index > 0, size = 32.dp)
                        IconButtonTile(Icons.Rounded.KeyboardArrowDown, "下移第 ${index + 1} 步", onClick = {
                            if (index < steps.lastIndex) {
                                val next = steps.toMutableList()
                                val below = next[index + 1]
                                next[index + 1] = next[index]
                                next[index] = below
                                updateMacroSteps(controller, control.id, next)
                            }
                        }, enabled = index < steps.lastIndex, size = 32.dp)
                        IconButtonTile(Icons.Rounded.DeleteOutline, "删除第 ${index + 1} 步", onClick = {
                            updateMacroSteps(controller, control.id, steps.filterIndexed { i, _ -> i != index })
                        }, size = 32.dp)
                    }
                }
            }
            Spacer(Modifier.height(8.dp))
            Text("添加步骤", style = MaterialTheme.typography.titleMedium.copy(color = colors.ink))
            Spacer(Modifier.height(5.dp))
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                MacroAction.entries.forEach { action ->
                    LumioButton(macroActionLabel(action), {
                        if (action == MacroAction.PAUSE) {
                            updateMacroSteps(controller, control.id, steps + MacroStep(MacroAction.PAUSE, ms = OverlayLayout.MACRO_PAUSE_MS))
                        } else addingAction = action
                    }, primary = action == MacroAction.TAP, compact = true, modifier = Modifier.weight(1f))
                }
            }
            Text(
                "点按会按下 ${OverlayLayout.TAP_HOLD_MS} 毫秒后自动松开；等待默认 ${OverlayLayout.MACRO_PAUSE_MS} 毫秒，可每次增减 100 毫秒。点一下按键步骤可以换键。播放中再点一次连招键即可中止，所有按住的键都会松开。",
                style = MaterialTheme.typography.bodySmall.copy(color = colors.inkFaint),
                modifier = Modifier.padding(top = 6.dp),
            )
        }
    }
    val pickedAction = addingAction
    if (pickedAction != null) {
        MacroKeyPickerDialog(
            initial = null,
            onDismiss = { addingAction = null },
            onPicked = { key ->
                addingAction = null
                if (steps.size >= OverlayLayout.MAX_MACRO_STEPS) {
                    controller.notice = "连招最多 64 步，不能再加了。"
                } else {
                    updateMacroSteps(controller, control.id, steps + MacroStep(pickedAction, key = key))
                }
            },
        )
    }
    val editing = editingIndex
    if (editing != null) {
        MacroKeyPickerDialog(
            initial = steps.getOrNull(editing)?.key,
            onDismiss = { editingIndex = null },
            onPicked = { key ->
                editingIndex = null
                if (editing in steps.indices) {
                    val next = steps.toMutableList()
                    next[editing] = next[editing].copy(key = key)
                    updateMacroSteps(controller, control.id, next)
                }
            },
        )
    }
}

@Composable
private fun MacroKeyPickerDialog(initial: Int?, onDismiss: () -> Unit, onPicked: (Int) -> Unit) {
    val colors = LocalLumioColors.current
    var selected by remember(initial) { mutableStateOf(initial) }
    LumioDialog(open = true, onDismiss) {
        FloatingSurface(Modifier.widthIn(max = 520.dp).fillMaxWidth().heightIn(max = 640.dp)) {
            Column(Modifier.padding(20.dp)) {
                Text("选择连招按键", style = MaterialTheme.typography.titleLarge.copy(color = colors.ink))
                Spacer(Modifier.height(4.dp))
                Text("每一步只发送一个按键，修饰键也可以单独作为一步；不会在你的手机上输入任何内容。", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft))
                Spacer(Modifier.height(12.dp))
                LazyVerticalGrid(
                    columns = GridCells.Adaptive(minSize = 60.dp),
                    modifier = Modifier.weight(1f, fill = false).heightIn(min = 160.dp, max = 360.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    items(PICKER_KEYS) { key ->
                        KeyChoiceChip(Vk.names[key] ?: "?", selected == key, true) { selected = key }
                    }
                }
                Spacer(Modifier.height(12.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    LumioButton("取消", onDismiss, primary = false, modifier = Modifier.weight(1f))
                    LumioButton("使用 ${selected?.let { Vk.names[it] } ?: "请选择"}", { selected?.let(onPicked) }, enabled = selected != null, modifier = Modifier.weight(1.2f))
                }
            }
        }
    }
}

private val PICKER_KEYS: List<Int> = buildList {
    add(Vk.CTRL); add(Vk.SHIFT); add(Vk.ALT); add(Vk.WIN)
    add(Vk.ESC); add(Vk.TAB); add(Vk.ENTER); add(Vk.SPACE); add(Vk.BACK); add(Vk.DELETE)
    add(Vk.INSERT); add(Vk.HOME); add(Vk.END); add(Vk.PAGE_UP); add(Vk.PAGE_DOWN); add(Vk.PRINT)
    add(Vk.UP); add(Vk.DOWN); add(Vk.LEFT); add(Vk.RIGHT)
    for (i in 0 until 12) add(Vk.F1 + i)
    for (c in 'A'..'Z') add(c.code)
    for (c in '0'..'9') add(c.code)
    add(Vk.VOLUME_UP); add(Vk.VOLUME_DOWN); add(Vk.VOLUME_MUTE); add(Vk.PLAY)
}

@Composable
private fun KeyPickerDialog(initial: List<Int>, onDismiss: () -> Unit, onPicked: (List<Int>) -> Unit) {
    val colors = LocalLumioColors.current
    var selected by remember(initial) { mutableStateOf(initial.take(4)) }
    LumioDialog(open = true, onDismiss) {
        FloatingSurface(Modifier.widthIn(max = 520.dp).fillMaxWidth().heightIn(max = 640.dp)) {
            Column(Modifier.padding(20.dp)) {
                Text("选择按键", style = MaterialTheme.typography.titleLarge.copy(color = colors.ink))
                Spacer(Modifier.height(4.dp))
                Text("按下的顺序就是执行顺序。可组合 Ctrl、Shift、Alt、Win 与任意一个普通键，最多 4 个。", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkSoft))
                Spacer(Modifier.height(12.dp))
                SurfacePreview(selected, onRemove = { key -> selected = selected - key })
                Spacer(Modifier.height(10.dp))
                LazyVerticalGrid(
                    columns = GridCells.Adaptive(minSize = 60.dp),
                    modifier = Modifier.weight(1f, fill = false).heightIn(min = 160.dp, max = 360.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    items(PICKER_KEYS) { key ->
                        val name = Vk.names[key] ?: "?"
                        val isSelected = key in selected
                        val isModifier = key == Vk.CTRL || key == Vk.SHIFT || key == Vk.ALT || key == Vk.WIN
                        val enabled = when {
                            isSelected -> true
                            selected.size >= 4 -> false
                            isModifier -> selected.none { it == Vk.CTRL || it == Vk.SHIFT || it == Vk.ALT || it == Vk.WIN }
                            else -> selected.none { it !in setOf(Vk.CTRL, Vk.SHIFT, Vk.ALT, Vk.WIN) }
                        }
                        KeyChoiceChip(name, isSelected, enabled) {
                            selected = if (isSelected) selected - key else selected + key
                        }
                    }
                }
                Spacer(Modifier.height(12.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    LumioButton("取消", onDismiss, primary = false, modifier = Modifier.weight(1f))
                    LumioButton("使用 ${if (selected.isEmpty()) "请选择" else Vk.label(selected)}", { onPicked(selected) }, enabled = selected.isNotEmpty(), modifier = Modifier.weight(1.3f))
                }
            }
        }
    }
}

@Composable
private fun SurfacePreview(selected: List<Int>, onRemove: (Int) -> Unit) {
    val colors = LocalLumioColors.current
    Row(Modifier.fillMaxWidth().heightIn(min = 42.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
        if (selected.isEmpty()) {
            Text("还没有选择按键", style = MaterialTheme.typography.bodyMedium.copy(color = colors.inkFaint))
        } else {
            selected.forEach { key ->
                SurfaceKey(Vk.names[key] ?: "?", { onRemove(key) })
            }
        }
    }
}

@Composable
private fun SurfaceKey(name: String, onRemove: () -> Unit) {
    val colors = LocalLumioColors.current
    Row(
        Modifier.clip(RoundedCornerShape(8.dp)).background(colors.tealWash).clickable { onRemove() }.padding(horizontal = 10.dp, vertical = 7.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(name, style = MaterialTheme.typography.titleMedium.copy(color = colors.teal))
        Spacer(Modifier.width(5.dp))
        Icon(Icons.Rounded.Close, "移除", tint = colors.teal, modifier = Modifier.size(13.dp))
    }
}

@Composable
private fun KeyChoiceChip(name: String, selected: Boolean, enabled: Boolean, onClick: () -> Unit) {
    val colors = LocalLumioColors.current
    Box(
        Modifier
            .heightIn(min = 42.dp)
            .clip(RoundedCornerShape(8.dp))
            .background(if (selected) colors.teal else colors.surfaceHigh)
            .border(1.dp, if (selected) colors.teal else colors.line, RoundedCornerShape(8.dp))
            .clickable(enabled = enabled, onClick = onClick)
            .alpha(if (enabled) 1f else 0.38f)
            .padding(horizontal = 4.dp, vertical = 6.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(name, style = MaterialTheme.typography.bodyMedium.copy(color = if (selected) colors.onTeal else colors.ink, fontWeight = FontWeight.Medium), maxLines = 1, textAlign = TextAlign.Center)
    }
}
