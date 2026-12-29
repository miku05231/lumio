package app.lumio.cast.session

import kotlin.math.roundToInt

/**
 * Where the pointer of the other side is. Normally it is sent to a place, so that the pointer drawn here and the real one are the
 * same. A game hides the pointer and wants distances instead, at once: a place would turn its view around. But the pointer is also
 * reported as hidden while it is on another screen. So if it did not vanish because of something done here, it is fetched with a
 * single place first.
 */
class RemotePointer {
    var u = 0.5f
        private set
    var v = 0.5f
        private set
    /** Null: the other side says nothing about its pointer, as phones do. */
    var visible: Boolean? = null
        private set
    /** True while only distances make sense. */
    var relative = false
        private set
    private var actedMs = Long.MIN_VALUE / 2
    private var restX = 0f
    private var restY = 0f

    fun shown(on: Boolean, nowMs: Long) {
        if (visible == on) return
        relative = !on && visible == true && nowMs - actedMs < ACTED_MS
        visible = on
        restX = 0f; restY = 0f
    }

    /** Another screen or a new connection: nothing is known. */
    fun reset() {
        visible = null
        relative = false
    }

    /** A key or a click may be what makes a game take the pointer. */
    fun acted(nowMs: Long) { actedMs = nowMs }

    fun to(u: Float, v: Float) {
        this.u = u.coerceIn(0f, 1f)
        this.v = v.coerceIn(0f, 1f)
    }

    /** True when a button goes out with the place, or it would go wherever somebody at the other computer has left the mouse. */
    fun click(nowMs: Long): Boolean {
        acted(nowMs)
        if (visible != false) return true
        val fetch = !relative
        relative = true
        return fetch
    }

    /** Moves by pixels of the picture and calls either [place] or [distance]. */
    fun by(dx: Float, dy: Float, width: Int, height: Int, nowMs: Long, place: (Double, Double) -> Unit, distance: (Int, Int) -> Unit) {
        acted(nowMs)
        to(u + dx / width.coerceAtLeast(1), v + dy / height.coerceAtLeast(1))
        if (visible == false && relative) {
            restX += dx; restY += dy
            val x = restX.roundToInt(); val y = restY.roundToInt()
            restX -= x; restY -= y
            if (x != 0 || y != 0) distance(x, y)
            return
        }
        if (visible == false) relative = true
        place(u.toDouble(), v.toDouble())
    }

    private companion object { const val ACTED_MS = 1500L }
}
