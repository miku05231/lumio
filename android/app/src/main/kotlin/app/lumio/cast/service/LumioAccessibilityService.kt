package app.lumio.cast.service

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.graphics.Path
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.util.DisplayMetrics
import android.view.Display
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import app.lumio.cast.media.CodecSupport
import app.lumio.core.InputTarget
import app.lumio.core.Log
import app.lumio.core.PadState
import app.lumio.core.SystemAction
import app.lumio.core.TouchPhase
import java.util.concurrent.atomic.AtomicReference
import kotlin.math.roundToInt

/**
 * Optional remote-control endpoint. The service is declared in the manifest but never enabled by the
 * app itself: the user turns it on in system accessibility settings after reading an explanation.
 * It injects only the gestures/text that a trusted, paired, first controller asks for while the
 * app's "allow control" setting is on.
 */
class LumioAccessibilityService : AccessibilityService(), InputTarget {
    private val main = Handler(Looper.getMainLooper())
    @Volatile private var connected = false
    private var pressed = false
    private var lastX = -1.0
    private var lastY = -1.0
    private val finger = LiveFinger()

    /**
     * One finger that follows the viewer while it moves. Android only takes finished strokes from a service, so a drag is sent
     * as a chain of short strokes that continue each other. Everything here runs on the main thread.
     */
    private inner class LiveFinger {
        private inner class Step(val kind: Int, val x: Int, val y: Int)
        private val steps = ArrayDeque<Step>()
        private var stroke: GestureDescription.StrokeDescription? = null
        private var x = 0
        private var y = 0
        private var busySince = 0L
        private var wheelX = 0.0
        private var wheelY = 0.0
        private var wheeling = false
        private val wheelEnd = Runnable { if (wheeling) { wheeling = false; add(UP, wheelX, wheelY) } }

        fun down(px: Double, py: Double) = main.post { endWheel(); add(DOWN, px, py) }
        fun move(px: Double, py: Double) = main.post { if (!wheeling) add(MOVE, px, py) }
        fun up(px: Double, py: Double) = main.post { if (!wheeling) add(UP, px, py) }

        /** Lets go without a click: a finger that has moved away does not press what lies under it. */
        fun cancel(px: Double, py: Double) = main.post {
            if (wheeling) return@post
            val (_, h) = screen()
            val away = if (py > h / 2.0) py - h * 0.05 else py + h * 0.05
            add(MOVE, px, away); add(UP, px, away)
        }

        /** The wheel pushes the page with a finger that is set down at the pointer and lifted a moment after the last notch. */
        fun wheel(atX: Double, atY: Double, dx: Double, dy: Double) = main.post {
            if (stroke != null && !wheeling) return@post
            val (w, h) = screen()
            val inside = wheelX + dx in w * 0.04..w * 0.96 && wheelY + dy in h * 0.06..h * 0.94
            if (wheeling && !inside) endWheel()
            if (!wheeling) {
                wheeling = true
                wheelX = atX.coerceIn(w * 0.05, w * 0.95); wheelY = atY.coerceIn(h * 0.12, h * 0.88)
                add(DOWN, wheelX, wheelY)
            }
            wheelX = (wheelX + dx).coerceIn(w * 0.04, w * 0.96); wheelY = (wheelY + dy).coerceIn(h * 0.06, h * 0.94)
            add(MOVE, wheelX, wheelY)
            main.removeCallbacks(wheelEnd)
            main.postDelayed(wheelEnd, 130)
        }

        private val late = Runnable { if (busySince != 0L) next() }

        private fun endWheel() { main.removeCallbacks(wheelEnd); wheelEnd.run() }

        private fun add(kind: Int, px: Double, py: Double) {
            // Whole pixels: a stroke must begin exactly where the one before it ended.
            val step = Step(kind, px.roundToInt().coerceAtLeast(0), py.roundToInt().coerceAtLeast(0))
            // Only the newest place counts while a stroke is still under way.
            if (kind == MOVE && steps.lastOrNull()?.kind == MOVE) steps[steps.size - 1] = step else steps.addLast(step)
            next()
        }

        private fun next() {
            val now = android.os.SystemClock.uptimeMillis()
            if (busySince != 0L && now - busySince < 600) return
            busySince = 0
            while (true) {
                val step = steps.removeFirstOrNull() ?: return
                val before = stroke
                val made = when {
                    step.kind == DOWN -> GestureDescription.StrokeDescription(line(step.x, step.y, step.x, step.y), 0, 1, true)
                    before == null -> null
                    step.kind == MOVE && step.x == x && step.y == y -> null
                    else -> before.continueStroke(line(x, y, step.x, step.y), 0, if (step.kind == UP) 8 else 12, step.kind == MOVE)
                } ?: continue
                x = step.x; y = step.y
                stroke = if (step.kind == UP) null else made
                busySince = now
                val sent = try { dispatchGesture(GestureDescription.Builder().addStroke(made).build(), done, main) } catch (e: Exception) { Log.w(TAG, "gesture refused: ${e.message}"); false }
                if (sent) {
                    // Should the answer never come, the finger must not stay down for ever.
                    main.removeCallbacks(late)
                    main.postDelayed(late, 650)
                    return
                }
                fail()
            }
        }

        private fun line(x0: Int, y0: Int, x1: Int, y1: Int) = Path().apply { moveTo(x0.toFloat(), y0.toFloat()); lineTo(x1.toFloat(), y1.toFloat()) }

        private fun fail() {
            busySince = 0
            stroke = null
            // The rest of a broken drag has no finger any more; the next press starts afresh.
            while (steps.isNotEmpty() && steps.first().kind != DOWN) steps.removeFirst()
        }

        private val done = object : GestureResultCallback() {
            override fun onCompleted(gesture: GestureDescription?) { main.removeCallbacks(late); busySince = 0; next() }
            override fun onCancelled(gesture: GestureDescription?) { main.removeCallbacks(late); fail(); next() }
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        connected = true
        instance.set(this)
        Log.i(TAG, "accessibility control connected")
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit

    override fun onInterrupt() = Unit

    override fun onDestroy() {
        connected = false
        instance.compareAndSet(this, null)
        super.onDestroy()
    }

    override fun onUnbind(intent: android.content.Intent?): Boolean {
        connected = false
        instance.compareAndSet(this, null)
        return super.onUnbind(intent)
    }

    private fun screen(): Pair<Int, Int> {
        val dm = DisplayMetrics()
        try {
            @Suppress("DEPRECATION")
            getSystemService(android.hardware.display.DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)?.getRealMetrics(dm)
        } catch (_: Exception) {
            dm.setTo(resources.displayMetrics)
        }
        return dm.widthPixels.coerceAtLeast(1) to dm.heightPixels.coerceAtLeast(1)
    }

    private fun toPx(x: Int, y: Int): Pair<Float, Float> {
        val (w, h) = screen()
        return ((x.coerceIn(0, 65535) / 65535.0) * (w - 1)).toFloat() to ((y.coerceIn(0, 65535) / 65535.0) * (h - 1)).toFloat()
    }

    override fun pointerAbsolute(x: Int, y: Int) {
        val (px, py) = toPx(x, y)
        lastX = px.toDouble(); lastY = py.toDouble()
        if (pressed) finger.move(lastX, lastY)
    }

    override fun pointerRelative(dx: Int, dy: Int) {
        val (w, h) = screen()
        if (lastX < 0) { lastX = w / 2.0; lastY = h / 2.0 }
        // Host relative units are a fraction of the remote picture; on a touchscreen pointer we move one pixel per unit.
        lastX = (lastX + dx).coerceIn(0.0, (w - 1).toDouble())
        lastY = (lastY + dy).coerceIn(0.0, (h - 1).toDouble())
        if (pressed) finger.move(lastX, lastY)
    }

    override fun button(button: Int, down: Boolean, x: Int, y: Int) {
        if (button != 1) {
            // As on most phones with a mouse: right goes back, the wheel button goes home.
            if (down) system(if (button == 3) SystemAction.HOME else SystemAction.BACK)
            return
        }
        if (x >= 0 && y >= 0) { val (px, py) = toPx(x, y); lastX = px.toDouble(); lastY = py.toDouble() }
        if (lastX < 0) { val (w, h) = screen(); lastX = w / 2.0; lastY = h / 2.0 }
        if (down) { pressed = true; finger.down(lastX, lastY) } else if (pressed) { pressed = false; finger.up(lastX, lastY) }
    }

    override fun wheel(vertical: Int, horizontal: Int) {
        if (vertical == 0 && horizontal == 0) return
        val (w, h) = screen()
        val cx = lastX.takeIf { it >= 0 } ?: (w / 2.0)
        val cy = lastY.takeIf { it >= 0 } ?: (h / 2.0)
        finger.wheel(cx, cy, horizontal / 120.0 * w * 0.09, vertical / 120.0 * h * 0.06)
    }

    override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) {
        if (pointer != 0) return
        val (px, py) = toPx(x, y)
        lastX = px.toDouble(); lastY = py.toDouble()
        when (phase) {
            TouchPhase.DOWN -> { pressed = true; finger.down(lastX, lastY) }
            TouchPhase.MOVE -> if (pressed) finger.move(lastX, lastY)
            TouchPhase.UP -> if (pressed) { pressed = false; finger.up(lastX, lastY) }
            TouchPhase.CANCEL -> releaseAll()
        }
    }

    override fun key(virtualKey: Int, scanCode: Int, down: Boolean) = Unit
    override fun gamepad(pad: Int, state: PadState) = Unit
    override fun releaseAll() { if (pressed) { pressed = false; finger.cancel(lastX, lastY) } }

    override fun system(action: Int) {
        when (action) {
            SystemAction.BACK -> performGlobalAction(GLOBAL_ACTION_BACK)
            SystemAction.HOME -> performGlobalAction(GLOBAL_ACTION_HOME)
            SystemAction.RECENTS -> performGlobalAction(GLOBAL_ACTION_RECENTS)
            SystemAction.NOTIFICATIONS -> performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS)
            SystemAction.LOCK -> performGlobalAction(GLOBAL_ACTION_LOCK_SCREEN)
        }
    }

    fun typeIntoFocusedField(text: String) {
        // From Android 13 on a service may write like a keyboard: at the cursor, in every field that takes a keyboard.
        if (Build.VERSION.SDK_INT >= 33 && inputMethod?.currentInputStarted == true) {
            val field = inputMethod?.currentInputConnection
            if (field != null) {
                field.commitText(text, 1, null)
                Log.i(TAG, "text: written like a keyboard")
                return
            }
        }
        val root = rootInActiveWindow
        var node = root?.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)
        if (node == null) node = root?.findFocus(AccessibilityNodeInfo.FOCUS_ACCESSIBILITY)
        if (node == null) { Log.w(TAG, "text: no focused field"); return }
        node.refresh()
        // The action sets the whole content, so what is there already goes with it. A password cannot be read and is typed anew.
        val old = if (node.isPassword || node.isShowingHintText) "" else node.text?.toString().orEmpty()
        val (all, end) = TextInsert.at(old, node.textSelectionStart, node.textSelectionEnd, text)
        val args = Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, all) }
        if (!node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)) {
            // Compose and some WebView fields want focus before accepting SetText.
            node.performAction(AccessibilityNodeInfo.ACTION_FOCUS)
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        }
        Log.i(TAG, "text: set as the content of a ${node.className}")
        node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, Bundle().apply {
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, end)
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, end)
        })
    }

    fun clipboardText(text: String) {
        main.post {
            try {
                getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("流光", text))
            } catch (e: Exception) { Log.w(TAG, "clipboard: ${e.message}") }
        }
    }

    fun lockNow() { main.post { performGlobalAction(GLOBAL_ACTION_LOCK_SCREEN) } }

    companion object {
        private const val TAG = "LumioA11y"
        private const val DOWN = 0
        private const val MOVE = 1
        private const val UP = 2
        private val instance = AtomicReference<LumioAccessibilityService?>()
        val current: InputTarget? get() = instance.get()?.takeIf { it.connected }

        fun isEnabled(context: Context): Boolean {
            return try {
                val enabled = Settings.Secure.getInt(context.contentResolver, Settings.Secure.ACCESSIBILITY_ENABLED, 0) == 1
                if (!enabled) return false
                val list = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: ""
                val me = ComponentName(context, LumioAccessibilityService::class.java).flattenToString()
                list.split(':').any { it.equals(me, true) || it.endsWith("/${LumioAccessibilityService::class.java.name}") }
            } catch (_: Exception) { false }
        }
    }
}
