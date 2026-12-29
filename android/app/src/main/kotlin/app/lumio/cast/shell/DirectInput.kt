package app.lumio.cast.shell

import android.os.SystemClock
import android.view.InputDevice
import android.view.InputEvent
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.MotionEvent
import app.lumio.core.InputTarget
import app.lumio.core.PadState
import app.lumio.core.SystemAction
import app.lumio.core.TouchPhase

/** Turns what a viewer sends into real touches, scrolling and keys. */
class DirectInput(private val screen: () -> Pair<Int, Int>, private val inject: (InputEvent) -> Unit, private val notifications: () -> Unit) : InputTarget {
    private class Finger(val id: Int, var x: Float, var y: Float, var pressure: Float)

    private val fingers = ArrayList<Finger>()
    private var downAt = 0L
    private var x = -1f
    private var y = -1f
    private val keys = LinkedHashMap<Int, Long>()
    private val repeats = HashMap<Int, Int>()

    private fun px(v: Int, size: Int) = v.coerceIn(0, 65535) / 65535f * (size - 1)

    private fun place(nx: Int, ny: Int) { val (w, h) = screen(); x = px(nx, w); y = px(ny, h) }

    private fun send(action: Int, index: Int = 0) {
        val now = SystemClock.uptimeMillis()
        val properties = Array(fingers.size) { MotionEvent.PointerProperties().apply { id = fingers[it].id; toolType = MotionEvent.TOOL_TYPE_FINGER } }
        val places = Array(fingers.size) { MotionEvent.PointerCoords().apply { x = fingers[it].x; y = fingers[it].y; pressure = fingers[it].pressure; size = 0.05f } }
        val event = MotionEvent.obtain(
            downAt, now, action or (index shl MotionEvent.ACTION_POINTER_INDEX_SHIFT), fingers.size, properties, places,
            0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0,
        )
        inject(event)
        event.recycle()
    }

    private fun down(id: Int, fx: Float, fy: Float, pressure: Float) {
        if (fingers.any { it.id == id } || fingers.size >= 10) return
        if (fingers.isEmpty()) downAt = SystemClock.uptimeMillis()
        fingers.add(Finger(id, fx, fy, pressure))
        if (fingers.size == 1) send(MotionEvent.ACTION_DOWN) else send(MotionEvent.ACTION_POINTER_DOWN, fingers.size - 1)
    }

    private fun move(id: Int, fx: Float, fy: Float) {
        val f = fingers.firstOrNull { it.id == id } ?: return
        if (f.x == fx && f.y == fy) return
        f.x = fx; f.y = fy
        send(MotionEvent.ACTION_MOVE)
    }

    private fun up(id: Int, fx: Float, fy: Float) {
        val index = fingers.indexOfFirst { it.id == id }
        if (index < 0) return
        move(id, fx, fy)
        if (fingers.size == 1) send(MotionEvent.ACTION_UP) else send(MotionEvent.ACTION_POINTER_UP, index)
        fingers.removeAt(index)
    }

    @Synchronized override fun pointerAbsolute(x: Int, y: Int) { place(x, y); move(MOUSE, this.x, this.y) }

    @Synchronized override fun pointerRelative(dx: Int, dy: Int) {
        val (w, h) = screen()
        if (x < 0) { x = w / 2f; y = h / 2f }
        x = (x + dx).coerceIn(0f, w - 1f); y = (y + dy).coerceIn(0f, h - 1f)
        move(MOUSE, x, y)
    }

    @Synchronized override fun button(button: Int, down: Boolean, x: Int, y: Int) {
        if (x >= 0 && y >= 0) place(x, y)
        if (this.x < 0) { val (w, h) = screen(); this.x = w / 2f; this.y = h / 2f }
        when (button) {
            1 -> if (down) down(MOUSE, this.x, this.y, 1f) else up(MOUSE, this.x, this.y)
            // As on most phones with a mouse: right goes back, the wheel button goes home.
            2, 4 -> if (down) tap(KeyEvent.KEYCODE_BACK)
            3 -> if (down) tap(KeyEvent.KEYCODE_HOME)
        }
    }

    @Synchronized override fun wheel(vertical: Int, horizontal: Int) {
        if (x < 0) { val (w, h) = screen(); x = w / 2f; y = h / 2f }
        val now = SystemClock.uptimeMillis()
        val event = MotionEvent.obtain(
            now, now, MotionEvent.ACTION_SCROLL, 1,
            arrayOf(MotionEvent.PointerProperties().apply { id = 0; toolType = MotionEvent.TOOL_TYPE_MOUSE }),
            arrayOf(MotionEvent.PointerCoords().also {
                it.x = x; it.y = y
                it.setAxisValue(MotionEvent.AXIS_VSCROLL, vertical / 120f)
                it.setAxisValue(MotionEvent.AXIS_HSCROLL, horizontal / 120f)
            }),
            0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0,
        )
        inject(event)
        event.recycle()
    }

    @Synchronized override fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) {
        place(x, y)
        when (phase) {
            TouchPhase.DOWN -> down(pointer and 0x0F, this.x, this.y, (pressure / 65535f).coerceIn(0.1f, 1f))
            TouchPhase.MOVE -> move(pointer and 0x0F, this.x, this.y)
            TouchPhase.UP -> up(pointer and 0x0F, this.x, this.y)
            TouchPhase.CANCEL -> cancel()
        }
    }

    private fun cancel() {
        if (fingers.isEmpty()) return
        send(MotionEvent.ACTION_CANCEL)
        fingers.clear()
    }

    private fun meta(): Int {
        var m = 0
        for (k in keys.keys) m = m or when (k) {
            KeyEvent.KEYCODE_SHIFT_LEFT -> KeyEvent.META_SHIFT_ON or KeyEvent.META_SHIFT_LEFT_ON
            KeyEvent.KEYCODE_SHIFT_RIGHT -> KeyEvent.META_SHIFT_ON or KeyEvent.META_SHIFT_RIGHT_ON
            KeyEvent.KEYCODE_CTRL_LEFT -> KeyEvent.META_CTRL_ON or KeyEvent.META_CTRL_LEFT_ON
            KeyEvent.KEYCODE_CTRL_RIGHT -> KeyEvent.META_CTRL_ON or KeyEvent.META_CTRL_RIGHT_ON
            KeyEvent.KEYCODE_ALT_LEFT -> KeyEvent.META_ALT_ON or KeyEvent.META_ALT_LEFT_ON
            KeyEvent.KEYCODE_ALT_RIGHT -> KeyEvent.META_ALT_ON or KeyEvent.META_ALT_RIGHT_ON
            KeyEvent.KEYCODE_META_LEFT -> KeyEvent.META_META_ON or KeyEvent.META_META_LEFT_ON
            else -> 0
        }
        return m
    }

    private fun event(action: Int, code: Int, since: Long, repeat: Int) =
        inject(KeyEvent(since, SystemClock.uptimeMillis(), action, code, repeat, meta(), KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD))

    @Synchronized fun tap(code: Int) {
        val now = SystemClock.uptimeMillis()
        event(KeyEvent.ACTION_DOWN, code, now, 0)
        event(KeyEvent.ACTION_UP, code, now, 0)
    }

    @Synchronized override fun key(virtualKey: Int, scanCode: Int, down: Boolean) {
        val code = androidKey(virtualKey)
        if (code == 0) return
        if (down) {
            val since = keys.getOrPut(code) { SystemClock.uptimeMillis() }
            val n = repeats[code] ?: 0
            repeats[code] = n + 1
            event(KeyEvent.ACTION_DOWN, code, since, n)
        } else {
            val since = keys.remove(code) ?: return
            repeats.remove(code)
            event(KeyEvent.ACTION_UP, code, since, 0)
        }
    }

    @Synchronized override fun gamepad(pad: Int, state: PadState) = Unit

    @Synchronized override fun system(action: Int) {
        when (action) {
            SystemAction.BACK -> tap(KeyEvent.KEYCODE_BACK)
            SystemAction.HOME -> tap(KeyEvent.KEYCODE_HOME)
            SystemAction.RECENTS -> tap(KeyEvent.KEYCODE_APP_SWITCH)
            SystemAction.NOTIFICATIONS -> notifications()
            SystemAction.LOCK -> tap(KeyEvent.KEYCODE_SLEEP)
        }
    }

    @Synchronized override fun releaseAll() {
        cancel()
        for ((code, since) in keys.toList()) { keys.remove(code); event(KeyEvent.ACTION_UP, code, since, 0) }
        repeats.clear()
    }

    companion object {
        /** Finger number of the mouse; touches of a viewer use 0 to 15. */
        private const val MOUSE = 20

        /** Windows virtual key to Android key code, 0 when there is none. */
        fun androidKey(vk: Int): Int = when (vk) {
            in 0x41..0x5A -> KeyEvent.KEYCODE_A + (vk - 0x41)
            in 0x30..0x39 -> KeyEvent.KEYCODE_0 + (vk - 0x30)
            in 0x60..0x69 -> KeyEvent.KEYCODE_NUMPAD_0 + (vk - 0x60)
            in 0x70..0x7B -> KeyEvent.KEYCODE_F1 + (vk - 0x70)
            0x08 -> KeyEvent.KEYCODE_DEL
            0x09 -> KeyEvent.KEYCODE_TAB
            0x0D -> KeyEvent.KEYCODE_ENTER
            0x10, 0xA0 -> KeyEvent.KEYCODE_SHIFT_LEFT
            0xA1 -> KeyEvent.KEYCODE_SHIFT_RIGHT
            0x11, 0xA2 -> KeyEvent.KEYCODE_CTRL_LEFT
            0xA3 -> KeyEvent.KEYCODE_CTRL_RIGHT
            0x12, 0xA4 -> KeyEvent.KEYCODE_ALT_LEFT
            0xA5 -> KeyEvent.KEYCODE_ALT_RIGHT
            0x5B, 0x5C -> KeyEvent.KEYCODE_META_LEFT
            0x14 -> KeyEvent.KEYCODE_CAPS_LOCK
            0x1B -> KeyEvent.KEYCODE_ESCAPE
            0x20 -> KeyEvent.KEYCODE_SPACE
            0x21 -> KeyEvent.KEYCODE_PAGE_UP
            0x22 -> KeyEvent.KEYCODE_PAGE_DOWN
            0x23 -> KeyEvent.KEYCODE_MOVE_END
            0x24 -> KeyEvent.KEYCODE_MOVE_HOME
            0x25 -> KeyEvent.KEYCODE_DPAD_LEFT
            0x26 -> KeyEvent.KEYCODE_DPAD_UP
            0x27 -> KeyEvent.KEYCODE_DPAD_RIGHT
            0x28 -> KeyEvent.KEYCODE_DPAD_DOWN
            0x2D -> KeyEvent.KEYCODE_INSERT
            0x2E -> KeyEvent.KEYCODE_FORWARD_DEL
            0x6A -> KeyEvent.KEYCODE_NUMPAD_MULTIPLY
            0x6B -> KeyEvent.KEYCODE_NUMPAD_ADD
            0x6D -> KeyEvent.KEYCODE_NUMPAD_SUBTRACT
            0x6E -> KeyEvent.KEYCODE_NUMPAD_DOT
            0x6F -> KeyEvent.KEYCODE_NUMPAD_DIVIDE
            0xAD -> KeyEvent.KEYCODE_VOLUME_MUTE
            0xAE -> KeyEvent.KEYCODE_VOLUME_DOWN
            0xAF -> KeyEvent.KEYCODE_VOLUME_UP
            0xB0 -> KeyEvent.KEYCODE_MEDIA_NEXT
            0xB1 -> KeyEvent.KEYCODE_MEDIA_PREVIOUS
            0xB3 -> KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
            0xBA -> KeyEvent.KEYCODE_SEMICOLON
            0xBB -> KeyEvent.KEYCODE_EQUALS
            0xBC -> KeyEvent.KEYCODE_COMMA
            0xBD -> KeyEvent.KEYCODE_MINUS
            0xBE -> KeyEvent.KEYCODE_PERIOD
            0xBF -> KeyEvent.KEYCODE_SLASH
            0xC0 -> KeyEvent.KEYCODE_GRAVE
            0xDB -> KeyEvent.KEYCODE_LEFT_BRACKET
            0xDC -> KeyEvent.KEYCODE_BACKSLASH
            0xDD -> KeyEvent.KEYCODE_RIGHT_BRACKET
            0xDE -> KeyEvent.KEYCODE_APOSTROPHE
            else -> 0
        }
    }
}
