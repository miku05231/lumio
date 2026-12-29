package app.lumio.core

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64

/** The arithmetic of the numeric comparison (PROTOCOL 3.2). */
object Pairing {
    private val COMMIT = "lumio-commit".toByteArray()
    private val SAS = "lumio-sas".toByteArray()

    fun randomNonce(): ByteArray = ByteArray(32).also { SecureRandom().nextBytes(it) }
    fun commitment(viewerNonce: ByteArray): ByteArray = sha256(COMMIT, viewerNonce)

    fun code(viewerFingerprint: ByteArray, hostFingerprint: ByteArray, viewerNonce: ByteArray, hostNonce: ByteArray): String {
        val hash = sha256(SAS, viewerFingerprint, hostFingerprint, viewerNonce, hostNonce)
        val number = (hash.u32(0).toLong() and 0xFFFFFFFFL) % 1_000_000
        return number.toString().padStart(6, '0')
    }

    fun encode(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)

    /** Exactly [length] bytes, or null. */
    fun decode(text: String?, length: Int): ByteArray? = try {
        text?.let { Base64.getDecoder().decode(it) }?.takeIf { it.size == length }
    } catch (_: IllegalArgumentException) {
        null
    }

    fun same(a: ByteArray, b: ByteArray): Boolean = MessageDigest.isEqual(a, b)
}

/** Three refusals from one address: ignored for a minute. One pairing at a time. */
class PairingGate(private val clockMs: () -> Long = { System.nanoTime() / 1_000_000 }) {
    private class Record(var refusals: Int, var blockedUntil: Long)

    private val records = HashMap<String, Record>()
    private var active = false

    @Synchronized
    fun isBlocked(address: String): Boolean = (records[address]?.blockedUntil ?: 0L) > clockMs()

    @Synchronized
    fun enter(): Boolean {
        if (active) return false
        active = true
        return true
    }

    @Synchronized
    fun leave() { active = false }

    @Synchronized
    fun refused(address: String) {
        if (records.size > 256) records.values.removeIf { it.blockedUntil < clockMs() }
        val r = records.getOrPut(address) { Record(0, 0) }
        if (++r.refusals >= 3) {
            r.refusals = 0
            r.blockedUntil = clockMs() + 60_000
        }
    }

    @Synchronized
    fun accepted(address: String) { records.remove(address) }
}
