package app.lumio.cast

import android.view.InputDevice
import android.view.InputEvent
import android.view.KeyEvent
import android.view.MotionEvent
import app.lumio.cast.shell.DirectInput
import app.lumio.core.SystemAction
import app.lumio.core.TouchPhase
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class DirectInputTest {
    private val events = ArrayList<InputEvent>()
    private var shade = 0
    private val input = DirectInput({ 1001 to 2001 }, { events.add(if (it is MotionEvent) MotionEvent.obtain(it) else it) }, { shade++ })
    private fun motions() = events.filterIsInstance<MotionEvent>()
    private fun keys() = events.filterIsInstance<KeyEvent>().map { it.action to it.keyCode }

    @Test fun aDragIsSentWhileItHappens() {
        input.pointerAbsolute(0, 0)
        assertEquals(0, events.size) // a pointer without a button touches nothing
        input.button(1, true, 32768, 32768)
        input.pointerAbsolute(32768, 16384)
        input.pointerAbsolute(32768, 0)
        input.button(1, false, 32768, 0)
        assertEquals(listOf(MotionEvent.ACTION_DOWN, MotionEvent.ACTION_MOVE, MotionEvent.ACTION_MOVE, MotionEvent.ACTION_UP), motions().map { it.actionMasked })
        assertEquals(500f, motions()[0].x, 1f); assertEquals(1000f, motions()[0].y, 1f); assertEquals(0f, motions()[3].y, 1f)
        assertTrue(motions().all { it.source == InputDevice.SOURCE_TOUCHSCREEN && it.downTime == motions()[0].downTime })
    }

    @Test fun twoFingers() {
        input.touch(0, TouchPhase.DOWN, 100, 100, 65535)
        input.touch(1, TouchPhase.DOWN, 9000, 9000, 65535)
        input.touch(1, TouchPhase.MOVE, 12000, 12000, 65535)
        input.touch(0, TouchPhase.UP, 100, 100, 0)
        input.touch(1, TouchPhase.UP, 12000, 12000, 0)
        assertEquals(
            listOf(MotionEvent.ACTION_DOWN, MotionEvent.ACTION_POINTER_DOWN, MotionEvent.ACTION_MOVE, MotionEvent.ACTION_POINTER_UP, MotionEvent.ACTION_UP),
            motions().map { it.actionMasked },
        )
        assertEquals(1, motions()[1].actionIndex); assertEquals(0, motions()[3].actionIndex)
        assertEquals(listOf(1, 2, 2, 2, 1), motions().map { it.pointerCount })
        assertEquals(1, motions()[4].getPointerId(0))
    }

    @Test fun nothingStaysHeld() {
        input.button(1, true, 1, 1)
        input.key(0xA0, 0, true); input.key(0x41, 0, true); input.key(0x41, 0, true)
        assertEquals(1, (events.last() as KeyEvent).repeatCount)
        assertTrue((events.last() as KeyEvent).isShiftPressed)
        events.clear()
        input.releaseAll()
        assertEquals(MotionEvent.ACTION_CANCEL, motions().single().actionMasked)
        assertEquals(setOf(KeyEvent.ACTION_UP to KeyEvent.KEYCODE_SHIFT_LEFT, KeyEvent.ACTION_UP to KeyEvent.KEYCODE_A), keys().toSet())
        events.clear()
        input.releaseAll(); input.button(1, false, 1, 1); input.key(0x41, 0, false)
        assertEquals(0, events.size)
    }

    @Test fun buttonsWheelAndSystemKeys() {
        input.button(2, true, 5, 5); input.button(2, false, 5, 5)
        assertEquals(listOf(KeyEvent.ACTION_DOWN to KeyEvent.KEYCODE_BACK, KeyEvent.ACTION_UP to KeyEvent.KEYCODE_BACK), keys())
        input.wheel(120, 0)
        assertEquals(MotionEvent.ACTION_SCROLL, motions().last().actionMasked)
        assertEquals(1f, motions().last().getAxisValue(MotionEvent.AXIS_VSCROLL), 0.01f)
        input.system(SystemAction.NOTIFICATIONS)
        assertEquals(1, shade)
        assertEquals(KeyEvent.KEYCODE_ENTER, DirectInput.androidKey(0x0D))
        assertEquals(0, DirectInput.androidKey(0xFF))
    }
}
