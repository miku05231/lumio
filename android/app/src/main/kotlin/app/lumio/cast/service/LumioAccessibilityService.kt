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
import kotlin.math.abs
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
    private var lastX = -1.0
    private var lastY = -1.0
    private var downX = 0.0
    private var downY = 0.0
    private var downAt = 0L
    private var dragging = false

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

    private fun dispatch(path: Path, durationMs: Long): Boolean {
        if (!connected) return false
        val safe = durationMs.coerceIn(20L, 2000L)
        return try {
            dispatchGesture(GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, safe)).build(), null, null)
        } catch (e: Exception) {
            Log.w(TAG, "gesture refused: ${e.message}")
            false
        }
    }

    private fun tapAt(x: Double, y: Double) {
        val path = Path().apply { moveTo(x.toFloat(), y.toFloat()); lineTo((x + 1).toFloat(), y.toFloat()) }
        dispatch(path, 50)
    }

    private fun dragFromTo(x0: Double, y0: Double, x1: Double, y1: Double, durationMs: Long) {
        val path = Path().apply { moveTo(x0.toFloat(), y0.toFloat()); lineTo(x1.toFloat(), y1.toFloat()) }
        dispatch(path, durationMs)
    }

    override fun pointerAbsolute(x: Int, y: Int) {
        val (px, py) = toPx(x, y)
        lastX = px.toDouble(); lastY = py.toDouble()
    }

    override fun pointerRelative(dx: Int, dy: Int) {
        val (w, h) = screen()
        if (lastX < 0) { lastX = w / 2.0; lastY = h / 2.0 }
        // Host relative units are a fraction of the remote picture; on a touchscreen pointer we move one pixel per unit.
        lastX = (lastX + dx).coerceIn(0.0, (w - 1).toDouble())
        lastY = (lastY + dy).coerceIn(0.0, (h - 1).toDouble())
    }

    override fun button(button: Int, down: Boolean, x: Int, y: Int) {
        if (button != 1) return // Accessibility gestures have no secondary-button equivalent.
        if (x >= 0 && y >= 0) { val (px, py) = toPx(x, y); lastX = px.toDouble(); lastY = py.toDouble() }
        if (lastX < 0) { val (w, h) = screen(); lastX = w / 2.0; lastY = h / 2.0 }
        if (down) {
            downX = lastX; downY = lastY; downAt = android.os.SystemClock.uptimeMillis(); dragging = true
        } else if (dragging) {
            dragging = false
            val dx = lastX - downX; val dy = lastY - downY
            val elapsed = android.os.SystemClock.uptimeMillis() - downAt
            if (dx * dx + dy * dy > 12 * 12 || elapsed > 380) {
                dragFromTo(downX, downY, lastX, lastY, elapsed.coerceIn(60, 700))
            } else tapAt(lastX, lastY)
        }
    }

    override fun wheel(vertical: Int, horizontal: Int) {
        if (vertical == 0 && horizontal == 0) return
        val (w, h) = screen()
        val cx = lastX.takeIf { it >= 0 } ?: (w / 2.0)
        val cy = lastY.takeIf { it >= 0 } ?: (h / 2.0)
        val vNotches = (vertical / 120.0).coerceIn(-6.0, 6.0)
        val hNotches = (horizontal / 120.0).coerceIn(-6.0, 6.0)
        // Fingers follow the scroll direction: swipe down scrolls up (positive vertical).
        val dx = hNotches / 6.0 * w * 0.35
        val dy = vNotches / 6.0 * h * 0.35
        val sx = (cx - dx / 2).coerceIn(2.0, w - 2.0)
        val sy = (cy - dy / 2).coerceIn(2.0, h - 2.0)
        val ex = (cx + dx / 2).coerceIn(2.0, w - 2.0)
        val ey = (cy + dy / 2).coerceIn(2.0, h - 2.0)
        dragFromTo(sx, sy, ex, ey, (120 + 60 * maxOf(abs(hNotches), abs(vNotches))).toLong())
    }

    override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) {
        if (pointer != 0) return
        val (px, py) = toPx(x, y)
        when (phase) {
            TouchPhase.DOWN -> { downX = px.toDouble(); downY = py.toDouble(); lastX = downX; lastY = downY; downAt = android.os.SystemClock.uptimeMillis(); dragging = true }
            TouchPhase.MOVE -> if (dragging) { lastX = px.toDouble(); lastY = py.toDouble() }
            TouchPhase.UP -> if (dragging) {
                dragging = false
                val elapsed = android.os.SystemClock.uptimeMillis() - downAt
                val dx = px - downX; val dy = py - downY
                if (dx * dx + dy * dy > 12 * 12) dragFromTo(downX, downY, px.toDouble(), py.toDouble(), elapsed.coerceIn(60, 900)) else tapAt(downX, downY)
            }
            TouchPhase.CANCEL -> dragging = false
        }
    }

    override fun key(virtualKey: Int, scanCode: Int, down: Boolean) = Unit
    override fun gamepad(pad: Int, state: PadState) = Unit
    override fun releaseAll() { dragging = false }

    private fun gestureSwipeFromTop() {
        val (w, h) = screen()
        dragFromTo(w / 2.0, 1.0, w / 2.0, h * 0.68, 280)
        Log.i(TAG, "notification shade gesture on API ${Build.VERSION.SDK_INT}")
    }

    override fun system(action: Int) {
        when (action) {
            SystemAction.BACK -> performGlobalAction(GLOBAL_ACTION_BACK)
            SystemAction.HOME -> performGlobalAction(GLOBAL_ACTION_HOME)
            SystemAction.RECENTS -> performGlobalAction(GLOBAL_ACTION_RECENTS)
            SystemAction.NOTIFICATIONS -> {
                if (Build.VERSION.SDK_INT >= 31) performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS) else gestureSwipeFromTop()
            }
            SystemAction.LOCK -> performGlobalAction(GLOBAL_ACTION_LOCK_SCREEN)
        }
    }

    fun typeIntoFocusedField(text: String) {
        val root = rootInActiveWindow
        var node = root?.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)
        if (node == null) node = root?.findFocus(AccessibilityNodeInfo.FOCUS_ACCESSIBILITY)
        if (node == null) { Log.w(TAG, "text: no focused field"); return }
        val args = Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text) }
        if (!node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)) {
            // Compose and some WebView fields want focus before accepting SetText.
            node.performAction(AccessibilityNodeInfo.ACTION_FOCUS)
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        }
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
