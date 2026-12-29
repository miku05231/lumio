package app.lumio.core

import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object Wire {
    const val VIDEO = 1
    const val AUDIO = 2
    const val INPUT = 3
    const val HELLO = 4
    const val NACK = 5
    const val PROBE = 6
    const val HOST_TO_VIEWER = 0
    const val VIEWER_TO_HOST = 1
    const val HEADER = 8
    const val TAG = 16
    const val OVERHEAD = HEADER + TAG
}

private fun nonce(target: ByteArray, salt: ByteArray, type: Int, dir: Int, seq: Int) {
    System.arraycopy(salt, 0, target, 0, 4)
    target[4] = type.toByte()
    target[5] = dir.toByte()
    target[6] = 0
    target[7] = 0
    target.putU32(8, seq)
}

/**
 * Encrypts the datagrams of one (direction, type). Not thread safe: each stream belongs to one thread,
 * or its caller holds a lock. The counter can never repeat; [seal] throws before it would wrap.
 */
class DatagramSealer(key: ByteArray, private val salt: ByteArray, private val type: Int, private val dir: Int, private val streamId: Int) {
    private val key = SecretKeySpec(key, "AES")
    private val cipher = Cipher.getInstance("AES/GCM/NoPadding")
    private val nonce = ByteArray(12)
    private var next = 0L

    /** Writes a whole datagram for [length] bytes of [payload] to [out] and returns its size. */
    fun seal(payload: ByteArray, offset: Int, length: Int, out: ByteArray): Int {
        check(next < 0xFFFF_FFFFL) { "datagram counter is used up" }
        val seq = next++.toInt()
        out[0] = type.toByte()
        out[1] = dir.toByte()
        out.putU16(2, streamId)
        out.putU32(4, seq)
        nonce(nonce, salt, type, dir, seq)
        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, nonce))
        cipher.updateAAD(out, 0, Wire.HEADER)
        return Wire.HEADER + cipher.doFinal(payload, offset, length, out, Wire.HEADER)
    }
}

/** Authenticates and decrypts what one receiving thread gets, and refuses duplicates. Not thread safe. */
class DatagramOpener(key: ByteArray, private val salt: ByteArray, private val dir: Int, private val streamId: Int) {
    private val key = SecretKeySpec(key, "AES")
    private val cipher = Cipher.getInstance("AES/GCM/NoPadding")
    private val nonce = ByteArray(12)
    private val windows = Array(Wire.PROBE + 1) { ReplayWindow() }

    var rejected = 0L
        private set

    /** Payload size in [out], or -1 when the datagram is not valid for this stream. */
    fun open(datagram: ByteArray, length: Int, out: ByteArray): Int {
        if (length < Wire.OVERHEAD) return reject()
        val type = datagram.u8(0)
        if (type !in Wire.VIDEO..Wire.PROBE || datagram.u8(1) != dir || datagram.u16(2) != streamId) return reject()
        val seq = datagram.u32(4)
        val window = windows[type]
        if (!window.isNew(seq)) return reject()
        nonce(nonce, salt, type, dir, seq)
        return try {
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, nonce))
            cipher.updateAAD(datagram, 0, Wire.HEADER)
            val size = cipher.doFinal(datagram, Wire.HEADER, length - Wire.HEADER, out, 0)
            window.mark(seq)
            size
        } catch (_: java.security.GeneralSecurityException) {
            // Forged, damaged or from an older session. Counted and shown in the diagnostics.
            reject()
        }
    }

    private fun reject(): Int {
        rejected++
        return -1
    }
}

/** Sliding window over the last 4096 sequence numbers. */
class ReplayWindow {
    private val bits = LongArray(SIZE / 64)
    private var top = -1L

    fun isNew(seq: Int): Boolean {
        val s = seq.toLong() and 0xFFFFFFFFL
        if (s > top) return true
        if (top - s >= SIZE) return false
        return bits[((s and MASK) ushr 6).toInt()] and (1L shl (s and 63).toInt()) == 0L
    }

    fun mark(seq: Int) {
        val s = seq.toLong() and 0xFFFFFFFFL
        if (s > top) {
            if (s - top >= SIZE) bits.fill(0)
            else for (i in top + 1..s) clear(i)
            top = s
        }
        val word = ((s and MASK) ushr 6).toInt()
        bits[word] = bits[word] or (1L shl (s and 63).toInt())
    }

    private fun clear(s: Long) {
        val word = ((s and MASK) ushr 6).toInt()
        bits[word] = bits[word] and (1L shl (s and 63).toInt()).inv()
    }

    private companion object {
        const val SIZE = 4096
        const val MASK = SIZE - 1L
    }
}
