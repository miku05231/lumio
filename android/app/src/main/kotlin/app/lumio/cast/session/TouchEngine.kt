package app.lumio.cast.session

import app.lumio.core.TouchPhase
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.hypot

/** How fingers on the picture act on the other device. */
enum class TouchMode { DIRECT, MOUSE, TRACKPAD }

/** What the gestures lead to. Points are in view pixels. */
interface TouchOutput {
    fun touch(slot: Int, phase: TouchPhase, x: Float, y: Float, pressure: Float)
    /** The pointer jumps to a point of the view. */
    fun pointerTo(x: Float, y: Float)
    /** The pointer moves by a distance (trackpad). */
    fun pointerBy(dx: Float, dy: Float)
    fun button(button: Int, down: Boolean)
    fun wheel(vertical: Int, horizontal: Int)
    fun transform(factor: Float, focusX: Float, focusY: Float, dx: Float, dy: Float)
    fun toggleKeyboard()
    fun tick()
}

/**
 * Turns raw fingers into remote input. No Android classes, so the gestures are tested on the JVM.
 * [density] is pixels per dp. Call [tick] once per frame while [busy].
 */
class TouchEngine(private val density: Float, private val out: TouchOutput) {
    var mode = TouchMode.TRACKPAD
        set(value) {
            if (field != value) cancel()
            field = value
        }
    /** Fingers only move and zoom the picture, whatever the mode is. */
    var zoomOnly = false
        set(value) {
            if (field != value) cancel()
            field = value
        }
    var pointerSpeed = 1f
    var naturalScroll = true

    private class Finger(val id: Long, val slot: Int, var x: Float, var y: Float, val downX: Float, val downY: Float, val downMs: Long)
    private enum class State { IDLE, ONE, DRAG, SCROLL, ZOOM, TWO, MANY, DONE }

    private val fingers = ArrayList<Finger>()
    private var state = State.IDLE
    private var startMs = 0L
    private var most = 0
    private var moved = false
    private var lastTapMs = -10_000L
    private var lastTapX = 0f
    private var lastTapY = 0f
    private var anchorX = 0f
    private var anchorY = 0f
    private var span = 0f
    private var startSpan = 0f
    private var focusX = 0f
    private var focusY = 0f
    private var startFocusX = 0f
    private var startFocusY = 0f
    private var leftDown = false
    private var wheelX = 0f
    private var wheelY = 0f
    private var velocityX = 0f
    private var velocityY = 0f
    private var lastMoveMs = 0L
    private var flingMs = 0L
    private var flinging = false

    private val slop = 8 * density
    val busy: Boolean get() = flinging || state == State.ONE || state == State.TWO

    private val direct get() = mode == TouchMode.DIRECT && !zoomOnly

    fun down(id: Long, x: Float, y: Float, pressure: Float, ms: Long) {
        flinging = false
        if (fingers.any { it.id == id }) return
        val slot = (0..9).firstOrNull { s -> fingers.none { it.slot == s } } ?: return
        if (fingers.isEmpty()) {
            startMs = ms
            most = 0
            moved = false
        }
        fingers += Finger(id, slot, x, y, x, y, ms)
        most = maxOf(most, fingers.size)
        if (direct) {
            if (state == State.DONE) return
            state = State.ONE
            out.touch(slot, TouchPhase.DOWN, x, y, pressure)
            return
        }
        when (fingers.size) {
            1 -> beginOne(x, y, ms)
            2 -> if (state == State.ONE || state == State.TWO) {
                state = State.TWO
                resetPair()
                startSpan = span
                startFocusX = focusX
                startFocusY = focusY
            }
            else -> if (state != State.DRAG) state = State.MANY
        }
    }

    private fun beginOne(x: Float, y: Float, ms: Long) {
        state = State.ONE
        if (zoomOnly) return
        val again = ms - lastTapMs < DOUBLE_TAP_MS && hypot(x - lastTapX, y - lastTapY) < 48 * density
        anchorX = if (again) lastTapX else x
        anchorY = if (again) lastTapY else y
        if (mode == TouchMode.MOUSE) {
            // The second tap of a double click hits the same spot, however shaky the finger is.
            out.pointerTo(anchorX, anchorY)
        } else if (again) {
            // Tap, then touch and move: drag with the left button.
            press()
            state = State.DRAG
        }
    }

    private fun press() {
        if (!leftDown) {
            leftDown = true
            out.button(1, true)
        }
    }

    private fun release() {
        if (leftDown) {
            leftDown = false
            out.button(1, false)
        }
    }

    fun move(id: Long, x: Float, y: Float, pressure: Float, ms: Long) {
        val f = fingers.firstOrNull { it.id == id } ?: return
        val dx = x - f.x
        val dy = y - f.y
        if (dx == 0f && dy == 0f) return
        f.x = x
        f.y = y
        if (direct) {
            if (hypot(x - f.downX, y - f.downY) > slop) moved = true
            if (state != State.DONE) out.touch(f.slot, TouchPhase.MOVE, x, y, pressure)
            return
        }
        when (state) {
            State.ONE -> {
                if (!moved && hypot(x - f.downX, y - f.downY) < slop) return
                val first = !moved
                moved = true
                when {
                    zoomOnly -> out.transform(1f, x, y, dx, dy)
                    mode == TouchMode.TRACKPAD -> movePointer(dx, dy, ms)
                    else -> {
                        if (first) {
                            out.pointerTo(f.downX, f.downY)
                            press()
                            state = State.DRAG
                        }
                        out.pointerTo(x, y)
                    }
                }
            }
            State.DRAG -> if (f === fingers.first()) {
                moved = true
                if (mode == TouchMode.TRACKPAD) movePointer(dx, dy, ms) else out.pointerTo(x, y)
            }
            State.TWO, State.SCROLL, State.ZOOM -> pair(ms)
            else -> if (hypot(x - f.downX, y - f.downY) > slop * 2) moved = true
        }
        lastMoveMs = ms
    }

    /** Slow movements are exact, fast ones carry far. */
    private fun movePointer(dx: Float, dy: Float, ms: Long) {
        val elapsed = (ms - lastMoveMs).coerceIn(1, 50)
        val speed = hypot(dx, dy) / density / elapsed
        val gain = pointerSpeed * (0.9f + 1.1f * (speed / 0.8f).coerceAtMost(1.6f))
        out.pointerBy(dx * gain, dy * gain)
    }

    private fun resetPair() {
        val a = fingers[0]
        val b = fingers[1]
        span = hypot(a.x - b.x, a.y - b.y).coerceAtLeast(1f)
        focusX = (a.x + b.x) / 2
        focusY = (a.y + b.y) / 2
    }

    private fun pair(ms: Long) {
        if (fingers.size < 2) return
        val oldSpan = span
        val oldX = focusX
        val oldY = focusY
        resetPair()
        if (state == State.TWO) {
            val stretch = abs(span - startSpan)
            val travel = hypot(focusX - startFocusX, focusY - startFocusY)
            if (maxOf(stretch, travel) < slop) return
            moved = true
            state = if (zoomOnly || stretch > travel * 1.4f) State.ZOOM else State.SCROLL
            velocityX = 0f
            velocityY = 0f
        }
        val dx = focusX - oldX
        val dy = focusY - oldY
        if (state == State.ZOOM) out.transform(span / oldSpan, focusX, focusY, dx, dy)
        else {
            scroll(dx, dy)
            val elapsed = (ms - lastMoveMs).coerceIn(1, 100).toFloat()
            val blend = (elapsed / 40f).coerceAtMost(1f)
            velocityX += (dx / elapsed - velocityX) * blend
            velocityY += (dy / elapsed - velocityY) * blend
        }
    }

    private fun scroll(dx: Float, dy: Float) {
        val sign = if (naturalScroll) 1 else -1
        wheelX -= sign * dx / density * WHEEL_PER_DP
        wheelY += sign * dy / density * WHEEL_PER_DP
        // Small steps keep the movement smooth; many programs still ignore very small ones.
        val v = (wheelY / WHEEL_STEP).toInt() * WHEEL_STEP
        val h = (wheelX / WHEEL_STEP).toInt() * WHEEL_STEP
        if (v == 0 && h == 0) return
        wheelY -= v
        wheelX -= h
        out.wheel(v, h)
    }

    fun up(id: Long, x: Float, y: Float, ms: Long) {
        val f = fingers.firstOrNull { it.id == id } ?: return
        if (direct) {
            fingers.remove(f)
            val threeTap = most == 3 && !moved && ms - startMs < THREE_TAP_MS
            if (state != State.DONE) {
                if (threeTap) {
                    // Three fingers that only tapped mean the keyboard: take the touches back.
                    out.touch(f.slot, TouchPhase.CANCEL, x, y, 0f)
                    fingers.forEach { out.touch(it.slot, TouchPhase.CANCEL, it.x, it.y, 0f) }
                    out.toggleKeyboard()
                    out.tick()
                    state = State.DONE
                } else out.touch(f.slot, TouchPhase.UP, x, y, 0f)
            }
            if (fingers.isEmpty()) state = State.IDLE
            return
        }
        val quick = ms - startMs < TAP_MS && !moved
        when (state) {
            State.ONE -> if (quick && !zoomOnly) {
                press()
                release()
                lastTapMs = ms
                lastTapX = anchorX
                lastTapY = anchorY
            }
            State.DRAG -> if (f === fingers.first()) {
                release()
                // A second tap without movement is a double click.
                if (!moved) lastTapMs = -10_000L
                state = State.DONE
            }
            State.TWO -> if (quick && !zoomOnly) {
                click(2)
                state = State.DONE
            } else state = State.DONE
            State.SCROLL -> {
                if (fingers.size == 2 && ms - lastMoveMs < 60 && hypot(velocityX, velocityY) > 0.25f * density) {
                    flinging = true
                    flingMs = ms
                }
                state = State.DONE
            }
            State.ZOOM -> state = State.DONE
            State.MANY -> if (most == 3 && quick3(ms)) {
                out.toggleKeyboard()
                out.tick()
                state = State.DONE
            }
            else -> {}
        }
        fingers.remove(f)
        if (fingers.isEmpty()) state = State.IDLE
    }

    private fun quick3(ms: Long) = !moved && ms - startMs < THREE_TAP_MS

    private fun click(button: Int) {
        out.button(button, true)
        out.button(button, false)
        out.tick()
    }

    /** Long presses and the roll-out of a scroll. */
    fun tick(ms: Long) {
        if (state == State.ONE && !direct && !zoomOnly && !moved && fingers.size == 1 && ms - startMs >= HOLD_MS) {
            if (mode == TouchMode.MOUSE) {
                click(2)
                state = State.DONE
            } else {
                press()
                out.tick()
                state = State.DRAG
                moved = true
            }
        }
        if (flinging) {
            val elapsed = (ms - flingMs).coerceIn(0, 50).toFloat()
            flingMs = ms
            scroll(velocityX * elapsed, velocityY * elapsed)
            val decay = exp(-elapsed / FLING_MS)
            velocityX *= decay
            velocityY *= decay
            if (hypot(velocityX, velocityY) < 0.03f * density) flinging = false
        }
    }

    /** The system took the gesture away, the mode changed or the window lost focus. */
    fun cancel() {
        if (direct && state != State.DONE) fingers.forEach { out.touch(it.slot, TouchPhase.CANCEL, it.x, it.y, 0f) }
        fingers.clear()
        release()
        flinging = false
        state = State.IDLE
    }

    private companion object {
        const val TAP_MS = 250L
        const val THREE_TAP_MS = 350L
        const val DOUBLE_TAP_MS = 280L
        const val HOLD_MS = 480L
        const val FLING_MS = 325f
        const val WHEEL_PER_DP = 2.4f
        const val WHEEL_STEP = 15
    }
}
