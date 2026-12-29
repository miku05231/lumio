package app.lumio.core

import java.security.MessageDigest

internal fun ByteArray.putU16(at: Int, v: Int) {
    this[at] = (v ushr 8).toByte()
    this[at + 1] = v.toByte()
}

internal fun ByteArray.putU32(at: Int, v: Int) {
    this[at] = (v ushr 24).toByte()
    this[at + 1] = (v ushr 16).toByte()
    this[at + 2] = (v ushr 8).toByte()
    this[at + 3] = v.toByte()
}

internal fun ByteArray.putU64(at: Int, v: Long) {
    putU32(at, (v ushr 32).toInt())
    putU32(at + 4, v.toInt())
}

internal fun ByteArray.u8(at: Int): Int = this[at].toInt() and 0xFF
internal fun ByteArray.u16(at: Int): Int = (u8(at) shl 8) or u8(at + 1)
internal fun ByteArray.i16(at: Int): Int = u16(at).toShort().toInt()
internal fun ByteArray.u32(at: Int): Int = (u8(at) shl 24) or (u8(at + 1) shl 16) or (u8(at + 2) shl 8) or u8(at + 3)
internal fun ByteArray.u64(at: Int): Long = (u32(at).toLong() shl 32) or (u32(at + 4).toLong() and 0xFFFFFFFFL)

internal fun sha256(vararg parts: ByteArray): ByteArray =
    MessageDigest.getInstance("SHA-256").run { parts.forEach(::update); digest() }

fun ByteArray.toHex(): String {
    val digits = "0123456789abcdef"
    val out = CharArray(size * 2)
    for (i in indices) {
        val v = u8(i)
        out[i * 2] = digits[v ushr 4]
        out[i * 2 + 1] = digits[v and 15]
    }
    return String(out)
}

fun String.hexToBytes(): ByteArray {
    require(length % 2 == 0) { "odd hex length" }
    return ByteArray(length / 2) {
        val hi = Character.digit(this[it * 2], 16)
        val lo = Character.digit(this[it * 2 + 1], 16)
        require(hi >= 0 && lo >= 0) { "not hex" }
        (hi * 16 + lo).toByte()
    }
}

/** Microseconds of a monotonic clock. */
fun nowUs(): Long = System.nanoTime() / 1000
