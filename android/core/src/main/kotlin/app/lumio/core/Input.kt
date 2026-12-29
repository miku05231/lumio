package app.lumio.core

import java.util.TreeMap

object InputKind {
    const val POINTER_ABSOLUTE = 1
    const val POINTER_RELATIVE = 2
    const val BUTTON = 3
    const val WHEEL = 4
    const val KEY = 5
    const val TOUCH = 6
    const val GAMEPAD = 7
    const val SYSTEM = 8
    const val RELEASE_ALL = 9

    /** Size of an event with its kind byte, 0 for unknown kinds. */
    fun size(kind: Int): Int = when (kind) {
        POINTER_ABSOLUTE, POINTER_RELATIVE -> 5
        BUTTON -> 11
        WHEEL -> 9
        KEY -> 10
        TOUCH -> 13
        GAMEPAD -> 14
        SYSTEM -> 6
        RELEASE_ALL -> 5
        else -> 0
    }

    fun continuous(kind: Int) = kind == POINTER_ABSOLUTE || kind == POINTER_RELATIVE || kind == GAMEPAD
}

/** What the host applies. Coordinates are 0..65535 over the picture; -1 means the current position. */
interface InputTarget {
    fun pointerAbsolute(x: Int, y: Int)
    fun pointerRelative(dx: Int, dy: Int)
    fun button(button: Int, down: Boolean, x: Int, y: Int)
    fun wheel(vertical: Int, horizontal: Int)
    fun key(virtualKey: Int, scanCode: Int, down: Boolean)
    fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int)
    fun gamepad(pad: Int, state: PadState)
    fun system(action: Int)
    fun releaseAll()
}

/**
 * Collects input events and turns them into payloads (PROTOCOL 4.5). Calls come from any thread and
 * never touch the network: [wake] tells the sending thread that [build] has something to send.
 */
class InputEncoder(private val wake: () -> Unit) {
    private class Buffer(capacity: Int) {
        val data = ByteArray(capacity)
        var length = 0
        fun clear() { length = 0 }
        fun copyFrom(other: Buffer) {
            System.arraycopy(other.data, 0, data, 0, other.length)
            length = other.length
        }
    }

    private val lock = Any()
    private var queue = ByteArray(4096)
    private var queued = 0
    private val previous = Buffer(MAX_NEW)
    private val beforePrevious = Buffer(MAX_NEW)
    private var eventId = 0
    private var absolute = false
    private var x = 0
    private var y = 0
    private var dx = 0
    private var dy = 0
    private val pads = arrayOfNulls<PadState>(16)
    private var padsDirty = 0

    private val held = HashSet<Int>()

    /** True while a button, key, finger or stick is held: the host must hear from us often, or it lets go. */
    val holding: Boolean get() = synchronized(lock) { held.isNotEmpty() } || padHeld

    private fun hold(what: Int, down: Boolean) { synchronized(lock) { if (down) held.add(what) else held.remove(what) } }

    private inline fun discrete(kind: Int, fill: ByteArray.(Int) -> Unit) {
        synchronized(lock) {
            val size = InputKind.size(kind)
            if (queued + size > queue.size) queue = queue.copyOf(queue.size * 2)
            queue[queued] = kind.toByte()
            queue.putU32(queued + 1, eventId++)
            queue.fill(queued + 5)
            queued += size
        }
        wake()
    }

    fun pointerAbsolute(x: Int, y: Int) {
        synchronized(lock) {
            this.x = x.coerceIn(0, 65535)
            this.y = y.coerceIn(0, 65535)
            absolute = true
        }
        wake()
    }

    fun pointerRelative(dx: Int, dy: Int) {
        synchronized(lock) {
            this.dx += dx
            this.dy += dy
        }
        wake()
    }

    fun button(button: Int, down: Boolean, x: Int = 65535, y: Int = 65535) = discrete(InputKind.BUTTON) {
        hold(button, down)
        this[it] = button.toByte()
        this[it + 1] = if (down) 1 else 0
        putU16(it + 2, x)
        putU16(it + 4, y)
    }

    fun wheel(vertical: Int, horizontal: Int) = discrete(InputKind.WHEEL) {
        putU16(it, vertical.coerceIn(-32768, 32767))
        putU16(it + 2, horizontal.coerceIn(-32768, 32767))
    }

    fun key(virtualKey: Int, scanCode: Int, down: Boolean) = discrete(InputKind.KEY) {
        hold(1000 + virtualKey, down)
        putU16(it, virtualKey)
        putU16(it + 2, scanCode)
        this[it + 4] = if (down) 1 else 0
    }

    fun touch(pointer: Int, phase: TouchPhase, x: Int, y: Int, pressure: Int) = discrete(InputKind.TOUCH) {
        hold(-1 - pointer, phase == TouchPhase.DOWN || phase == TouchPhase.MOVE)
        this[it] = pointer.toByte()
        this[it + 1] = phase.ordinal.toByte()
        putU16(it + 2, x.coerceIn(0, 65535))
        putU16(it + 4, y.coerceIn(0, 65535))
        putU16(it + 6, pressure.coerceIn(0, 65535))
    }

    fun gamepad(pad: Int, state: PadState) {
        if (pad !in pads.indices) return
        synchronized(lock) {
            if (pads[pad] == state) return
            pads[pad] = state
            padsDirty = padsDirty or (1 shl pad)
        }
        wake()
    }

    fun system(action: Int) = discrete(InputKind.SYSTEM) { this[it] = action.toByte() }

    fun releaseAll() {
        synchronized(lock) {
            // A pad that is still held here must not be refreshed after the release.
            pads.fill(null)
            padsDirty = 0
            absolute = false
            held.clear()
        }
        discrete(InputKind.RELEASE_ALL) {}
    }

    /** What [build] just produced; the sender repeats discrete and absolute state soon after. */
    var lastHadDiscrete = false
        private set
    var lastHadState = false
        private set
    val moreQueued: Boolean get() = synchronized(lock) { queued > 0 }
    /** A pad that is not at rest: its state is refreshed regularly, since a lost release would stick. */
    val padHeld: Boolean get() = synchronized(lock) { pads.any { it != null && it != REST } }

    /**
     * Writes the next payload to [out] and returns its size, 0 when nothing is new.
     * With [refresh] the repeated events and the newest continuous state go out again.
     */
    fun build(out: ByteArray, refresh: Boolean = false): Int = synchronized(lock) {
        if (refresh) for (i in pads.indices) if (pads[i] != null) padsDirty = padsDirty or (1 shl i)
        if (!refresh && queued == 0 && !absolute && dx == 0 && dy == 0 && padsDirty == 0) return 0
        var at = 0
        System.arraycopy(beforePrevious.data, 0, out, at, beforePrevious.length)
        at += beforePrevious.length
        System.arraycopy(previous.data, 0, out, at, previous.length)
        at += previous.length

        var take = 0
        while (take < queued) {
            val size = InputKind.size(queue.u8(take))
            if (take + size > MAX_NEW) break
            take += size
        }
        lastHadDiscrete = take > 0
        lastHadState = absolute || padsDirty != 0
        // A move that was made before a button press must not arrive after it.
        if (absolute) {
            out[at] = InputKind.POINTER_ABSOLUTE.toByte()
            out.putU16(at + 1, x)
            out.putU16(at + 3, y)
            at += 5
            absolute = false
        }
        if (dx != 0 || dy != 0) {
            val sx = dx.coerceIn(-32768, 32767)
            val sy = dy.coerceIn(-32768, 32767)
            out[at] = InputKind.POINTER_RELATIVE.toByte()
            out.putU16(at + 1, sx)
            out.putU16(at + 3, sy)
            at += 5
            dx -= sx
            dy -= sy
        }
        if (take > 0) {
            System.arraycopy(queue, 0, out, at, take)
            at += take
            beforePrevious.copyFrom(previous)
            System.arraycopy(queue, 0, previous.data, 0, take)
            previous.length = take
            System.arraycopy(queue, take, queue, 0, queued - take)
            queued -= take
        }
        for (i in pads.indices) {
            if (padsDirty and (1 shl i) == 0) continue
            val s = pads[i]!!
            out[at] = InputKind.GAMEPAD.toByte()
            out[at + 1] = i.toByte()
            out.putU16(at + 2, s.buttons)
            out[at + 4] = s.lt.toByte()
            out[at + 5] = s.rt.toByte()
            out.putU16(at + 6, s.lx)
            out.putU16(at + 8, s.ly)
            out.putU16(at + 10, s.rx)
            out.putU16(at + 12, s.ry)
            at += 14
        }
        padsDirty = 0
        return at
    }

    companion object {
        /** Room for the new events of one datagram: three times this plus the pads stays below 1100 bytes. */
        private const val MAX_NEW = 280
        const val MAX_PAYLOAD = 3 * MAX_NEW + 10 + 16 * 14
        private val REST = PadState()
    }
}

/** Applies input payloads: each discrete event once and in order, continuous state newest first. Not thread safe. */
class InputDecoder(private val target: InputTarget) {
    private class Waiting(val data: ByteArray, val sinceUs: Long)

    private val waiting = TreeMap<Long, Waiting>()
    private var next = -1L
    private var newestSeq = -1L
    private var lastDatagramUs = 0L
    private var dirty = false

    var malformed = 0L
        private set
    val hasGap: Boolean get() = waiting.isNotEmpty()

    /** Any authenticated datagram of the viewer counts as a sign of life. */
    fun alive(nowUs: Long) { lastDatagramUs = nowUs }

    fun onPayload(p: ByteArray, length: Int, seq: Int, nowUs: Long) {
        alive(nowUs)
        val s = seq.toLong() and 0xFFFFFFFFL
        val newest = s > newestSeq
        if (newest) newestSeq = s
        // Check everything first, so that a damaged payload has no effect at all.
        var at = 0
        while (at < length) {
            val size = InputKind.size(p.u8(at))
            if (size == 0 || at + size > length) { malformed++; return }
            at += size
        }
        at = 0
        while (at < length) {
            val kind = p.u8(at)
            val size = InputKind.size(kind)
            if (InputKind.continuous(kind)) {
                if (newest || kind == InputKind.POINTER_RELATIVE) applyContinuous(kind, p, at + 1)
            } else {
                val id = p.u32(at + 1).toLong() and 0xFFFFFFFFL
                if (next < 0) next = id
                if (id == next) {
                    applyDiscrete(kind, p, at + 5)
                    next++
                    drain()
                } else if (id > next && id - next < 4096 && !waiting.containsKey(id)) {
                    waiting[id] = Waiting(p.copyOfRange(at, at + size), nowUs)
                }
            }
            at += size
        }
    }

    private fun drain() {
        while (true) {
            val first = waiting.firstEntry() ?: return
            if (first.key > next) return
            waiting.pollFirstEntry()
            if (first.key < next) continue
            applyDiscrete(first.value.data.u8(0), first.value.data, 5)
            next++
        }
    }

    /** Gives up on gaps after 20 ms and releases everything after 1.5 s of silence. Call every few ms. */
    fun tick(nowUs: Long) {
        val first = waiting.firstEntry()
        if (first != null && nowUs - first.value.sinceUs >= 20_000) {
            next = first.key
            drain()
        }
        if (dirty && nowUs - lastDatagramUs >= 1_500_000) releaseAll()
    }

    fun releaseAll() {
        if (!dirty) return
        dirty = false
        target.releaseAll()
    }

    private fun applyContinuous(kind: Int, p: ByteArray, at: Int) {
        when (kind) {
            InputKind.POINTER_ABSOLUTE -> target.pointerAbsolute(p.u16(at), p.u16(at + 2))
            InputKind.POINTER_RELATIVE -> target.pointerRelative(p.i16(at), p.i16(at + 2))
            InputKind.GAMEPAD -> {
                dirty = true
                target.gamepad(
                    p.u8(at),
                    PadState(p.u16(at + 1), p.u8(at + 3), p.u8(at + 4), p.i16(at + 5), p.i16(at + 7), p.i16(at + 9), p.i16(at + 11)),
                )
            }
        }
    }

    private fun applyDiscrete(kind: Int, p: ByteArray, at: Int) {
        when (kind) {
            InputKind.BUTTON -> {
                dirty = true
                val x = p.u16(at + 2)
                val y = p.u16(at + 4)
                val current = x == 65535 && y == 65535
                target.button(p.u8(at), p.u8(at + 1) != 0, if (current) -1 else x, if (current) -1 else y)
            }
            InputKind.WHEEL -> target.wheel(p.i16(at), p.i16(at + 2))
            InputKind.KEY -> { dirty = true; target.key(p.u16(at), p.u16(at + 2), p.u8(at + 4) != 0) }
            InputKind.TOUCH -> {
                val phase = TouchPhase.entries.getOrNull(p.u8(at + 1)) ?: return
                dirty = true
                target.touch(p.u8(at), phase, p.u16(at + 2), p.u16(at + 4), p.u16(at + 6))
            }
            InputKind.SYSTEM -> target.system(p.u8(at))
            InputKind.RELEASE_ALL -> { dirty = false; target.releaseAll() }
        }
    }
}
