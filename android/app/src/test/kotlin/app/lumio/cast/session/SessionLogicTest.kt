package app.lumio.cast.session

import app.lumio.core.PadButton
import app.lumio.core.TouchPhase
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SessionLogicTest {
    private sealed interface Event {
        data class Touch(val slot: Int, val phase: TouchPhase, val x: Float, val y: Float, val pressure: Float) : Event
        data class PointerTo(val x: Float, val y: Float) : Event
        data class PointerBy(val dx: Float, val dy: Float) : Event
        data class Button(val button: Int, val down: Boolean) : Event
        data class Wheel(val vertical: Int, val horizontal: Int) : Event
        data class Transform(val factor: Float, val focusX: Float, val focusY: Float, val dx: Float, val dy: Float) : Event
        data object Keyboard : Event
        data object Tick : Event
    }

    private class Recorder : TouchOutput {
        val events = ArrayList<Event>()
        override fun touch(slot: Int, phase: TouchPhase, x: Float, y: Float, pressure: Float) {
            events += Event.Touch(slot, phase, x, y, pressure)
        }
        override fun pointerTo(x: Float, y: Float) { events += Event.PointerTo(x, y) }
        override fun pointerBy(dx: Float, dy: Float) { events += Event.PointerBy(dx, dy) }
        override fun button(button: Int, down: Boolean) { events += Event.Button(button, down) }
        override fun wheel(vertical: Int, horizontal: Int) { events += Event.Wheel(vertical, horizontal) }
        override fun transform(factor: Float, focusX: Float, focusY: Float, dx: Float, dy: Float) {
            events += Event.Transform(factor, focusX, focusY, dx, dy)
        }
        override fun toggleKeyboard() { events += Event.Keyboard }
        override fun tick() { events += Event.Tick }
        inline fun <reified T : Event> only(): List<T> = events.filterIsInstance<T>()
    }

    @Test
    fun fitCentresThePictureAndMapsBothWays() {
        val viewport = Viewport(viewWidth = 2000f, viewHeight = 1000f, videoWidth = 1920, videoHeight = 1080)

        assertEquals(1000f, viewport.height, 0.01f)
        assertEquals(1777.78f, viewport.width, 0.01f)
        assertEquals(111.11f, viewport.left, 0.01f)
        assertEquals(0f, viewport.top, 0.01f)
        assertEquals(0.5, viewport.u(1000f), 1e-6)
        assertEquals(0.5, viewport.v(500f), 1e-6)
        assertEquals(viewport.left, viewport.x(0.0), 0.01f)
        assertEquals(viewport.top, viewport.y(0.0), 0.01f)
        assertTrue(viewport.contains(1000f, 500f))
        assertFalse(viewport.contains(20f, 500f))
    }

    @Test
    fun fillCoversTheViewAndCropsTheOverflow() {
        val viewport = Viewport(viewWidth = 2000f, viewHeight = 1000f, videoWidth = 1920, videoHeight = 1080, fill = true)

        assertEquals(2000f, viewport.width, 0.01f)
        assertEquals(1125f, viewport.height, 0.01f)
        assertEquals(-62.5f, viewport.top, 0.01f)
        assertEquals(0f, viewport.left, 0.01f)
        assertTrue(viewport.contains(10f, 10f))
        assertTrue(viewport.top + viewport.height > viewport.viewHeight)
        assertTrue(viewport.v(0f) > 0.0)
        assertTrue(viewport.v(viewport.viewHeight) < 1.0)
    }

    @Test
    fun transformKeepsFocusStableClampsZoomAndStaysBounded() {
        val fitted = Viewport(viewWidth = 1000f, viewHeight = 1000f, videoWidth = 16, videoHeight = 9)
        val zoomed = fitted.transformed(2f, 500f, 500f, 0f, 0f)

        assertEquals(2f, zoomed.zoom, 0.0001f)
        assertEquals(500f, zoomed.x(0.5), 0.01f)
        assertEquals(500f, zoomed.y(0.5), 0.01f)
        assertEquals(6f, fitted.transformed(100f, 500f, 500f, 0f, 0f).zoom, 0f)
        assertEquals(1f, zoomed.transformed(0.01f, 500f, 500f, 0f, 0f).zoom, 0f)
        val pushed = zoomed.transformed(1f, 500f, 500f, 5000f, 5000f)
        assertEquals(0f, pushed.left, 0.01f)
        assertEquals(0f, pushed.top, 0.01f)
        assertEquals(1000f, pushed.width - pushed.viewWidth, 0.01f)
        assertEquals(125f, pushed.height - pushed.viewHeight, 0.01f)
    }

    @Test
    fun defaultOverlaysHaveExpectedControlsAndRoundTrip() {
        assertEquals(15, OverlayLayout.gamepad.controls.size)
        assertEquals(4, OverlayLayout.keys.controls.size)
        assertEquals(OverlayLayout.gamepad.controls.size, OverlayLayout.gamepad.controls.map { it.id }.distinct().size)
        assertEquals(PadButton.A, OverlayLayout.gamepad.controls.first { it.label == "A" }.button)
        assertEquals(listOf(Vk.CTRL, 'C'.code), OverlayLayout.keys.controls.first { it.label == "复制" }.keys)

        val restored = OverlayLayout.parse(OverlayLayout.gamepad.share())
        assertEquals(OverlayLayout.gamepad, restored)
        assertNull(OverlayLayout.parse("not a layout"))
        assertNull(OverlayLayout.parse("lumio-layout:{}"))
        assertNotNull(restored)
    }

    @Test
    fun overlayAddEditAndRemoveKeepIdsUnique() {
        val added = OverlayLayout.keys.plus { id -> OverlayControl(id, ControlKind.PAD_BUTTON, "F", 0.5f, 0.5f, button = PadButton.A) }
        assertEquals(5, added.controls.size)
        assertEquals(5, added.controls.last().id)
        val edited = added.with(added.controls.last().copy(x = 0.3f))
        assertEquals(0.3f, edited.controls.last().x, 0f)
        assertEquals(4, edited.without(5).controls.size)
    }

    @Test
    fun directTouchForwardsEveryPhaseWithItsSlot() {
        val out = Recorder()
        val engine = TouchEngine(2f, out)
        engine.mode = TouchMode.DIRECT

        engine.down(7, 10f, 20f, 0.8f, 0)
        engine.move(7, 15f, 25f, 0.6f, 10)
        engine.up(7, 15f, 25f, 20)

        assertEquals(
            listOf(
                Event.Touch(0, TouchPhase.DOWN, 10f, 20f, 0.8f),
                Event.Touch(0, TouchPhase.MOVE, 15f, 25f, 0.6f),
                Event.Touch(0, TouchPhase.UP, 15f, 25f, 0f),
            ),
            out.events,
        )
        assertFalse(engine.busy)
    }

    @Test
    fun directThreeFingerTapCancelsTouchesAndTogglesTheKeyboard() {
        val out = Recorder()
        val engine = TouchEngine(2f, out)
        engine.mode = TouchMode.DIRECT
        engine.down(1, 10f, 10f, 0.5f, 0)
        engine.down(2, 30f, 30f, 0.5f, 5)
        engine.down(3, 50f, 50f, 0.5f, 10)
        engine.up(1, 10f, 10f, 40)
        engine.up(2, 30f, 30f, 45)
        engine.up(3, 50f, 50f, 50)

        assertEquals(1, out.only<Event.Keyboard>().size)
        assertEquals(3, out.only<Event.Touch>().count { it.phase == TouchPhase.CANCEL })
        assertTrue(out.only<Event.Touch>().none { it.phase == TouchPhase.UP })
        assertEquals(1, out.only<Event.Tick>().size)
    }

    @Test
    fun directCancelReleasesEveryFingerWithoutAnUp() {
        val out = Recorder()
        val engine = TouchEngine(2f, out)
        engine.mode = TouchMode.DIRECT
        engine.down(1, 10f, 10f, 0.5f, 0)
        engine.down(2, 20f, 20f, 0.5f, 0)
        engine.cancel()
        engine.move(1, 100f, 100f, 0.5f, 20)

        assertEquals(2, out.only<Event.Touch>().count { it.phase == TouchPhase.CANCEL })
        assertEquals(4, out.only<Event.Touch>().size)
        assertFalse(engine.busy)
    }

    @Test
    fun trackpadTapClicksAndDragMovesThePointerRelatively() {
        val out = Recorder()
        val engine = TouchEngine(2f, out)
        engine.down(1, 100f, 100f, 0.5f, 0)
        engine.up(1, 100f, 100f, 100)
        assertEquals(listOf<Event>(Event.Button(1, true), Event.Button(1, false)), out.events)

        out.events.clear()
        val drag = TouchEngine(2f, out)
        drag.down(2, 100f, 100f, 0.5f, 500)
        drag.move(2, 140f, 120f, 0.5f, 516)
        val moved = out.only<Event.PointerBy>()
        assertEquals(1, moved.size)
        assertTrue(moved[0].dx > 55f)
        assertEquals(moved[0].dx, moved[0].dy * 2f, 0.05f)
        assertTrue(out.only<Event.PointerTo>().isEmpty())
        drag.up(2, 140f, 120f, 530)
    }

    @Test
    fun trackpadPinchAndScrollGoToDifferentOutputs() {
        val pinch = Recorder()
        val engine = TouchEngine(2f, pinch)
        engine.down(1, 200f, 200f, 0.5f, 0)
        engine.down(2, 300f, 200f, 0.5f, 0)
        engine.move(2, 400f, 200f, 0.5f, 10)
        val transform = pinch.only<Event.Transform>().single()
        assertEquals(2f, transform.factor, 0.001f)
        assertEquals(300f, transform.focusX, 0.01f)
        assertEquals(200f, transform.focusY, 0.01f)
        assertEquals(50f, transform.dx, 0.01f)
        assertTrue(pinch.only<Event.Wheel>().isEmpty())

        val scroll = Recorder()
        val second = TouchEngine(2f, scroll)
        second.down(1, 100f, 100f, 0.5f, 0)
        second.down(2, 200f, 100f, 0.5f, 0)
        second.move(1, 140f, 140f, 0.5f, 20)
        second.move(2, 240f, 140f, 0.5f, 20)
        val wheels = scroll.only<Event.Wheel>()
        assertTrue(wheels.isNotEmpty())
        assertTrue(wheels.any { it.vertical > 0 })
        assertTrue(scroll.only<Event.Transform>().isEmpty())
    }

    @Test
    fun zoomOnlyMovesTheLocalPictureWithoutRemoteInput() {
        val out = Recorder()
        val engine = TouchEngine(2f, out)
        engine.zoomOnly = true
        engine.down(1, 100f, 100f, 0.5f, 0)
        engine.move(1, 140f, 100f, 0.5f, 20)
        engine.up(1, 140f, 100f, 30)

        val transform = out.only<Event.Transform>().single()
        assertEquals(1f, transform.factor, 0f)
        assertEquals(140f, transform.focusX, 0f)
        assertEquals(40f, transform.dx, 0f)
        assertTrue(out.only<Event.PointerBy>().isEmpty())
        assertTrue(out.only<Event.Button>().isEmpty())
    }
}
