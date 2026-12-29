package app.lumio.core

import java.io.DataInputStream
import java.io.IOException
import java.net.InetAddress
import java.net.SocketTimeoutException
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLSocket

/** Framed messages over one TLS connection, with ping, round-trip time and silence detection. */
class ControlConnection(private val socket: SSLSocket, name: String) {
    interface Listener {
        fun onMessage(message: JsonObject)
        /** [data] is reused after the call returns. */
        fun onBinary(transferId: Long, offset: Long, data: ByteArray, at: Int, length: Int) {}
        fun onClosed(reason: String)
    }

    val peerFingerprint: ByteArray = Tls.fingerprintOf(socket)
    val peerFingerprintHex: String = peerFingerprint.toHex()
    val address: InetAddress = socket.inetAddress
    val protocol: String = socket.session.protocol

    private val input = DataInputStream(socket.inputStream.buffered(64 * 1024))
    private val output = socket.outputStream
    private val writeLock = Any()
    private val queue = LinkedBlockingQueue<Any>(1024)
    private val closed = AtomicBoolean()
    private var listener: Listener? = null
    private val reader = Thread({ readLoop() }, "$name-read")
    private val writer = Thread({ writeLoop() }, "$name-write")
    private var pingId = 0L

    @Volatile var rttUs = 0L
        private set

    /** Untrusted peers get small frames and a long silence limit, since a person may be comparing digits. */
    @Volatile var trusted = false
        set(value) {
            field = value
            runCatching { socket.soTimeout = if (value) SILENCE_MS else PAIRING_MS }
                .onFailure { Log.w(TAG, "timeout not set: ${it.message}") }
        }

    fun start(listener: Listener) {
        this.listener = listener
        trusted = trusted
        reader.isDaemon = true
        writer.isDaemon = true
        reader.start()
        writer.start()
    }

    fun send(type: String, vararg fields: Pair<String, Any?>): Boolean = send(mapOf("t" to type, *fields))

    fun send(message: JsonObject): Boolean {
        if (closed.get()) return false
        if (queue.offer(Json.write(message))) return true
        close("the peer does not read")
        return false
    }

    /** Writes the message before it returns, so that binary frames can follow it. Blocks. */
    fun sendNow(message: JsonObject) = writeText(Json.write(message))

    /**
     * Sends [length] bytes that the caller put at [BINARY_ROOM] in [frame]. Blocks while the connection is
     * full, so call it from a worker thread.
     */
    fun sendBinary(transferId: Long, offset: Long, frame: ByteArray, length: Int) {
        frame.putU32(0, 1 + 12 + length)
        frame[4] = 2
        frame.putU32(5, transferId.toInt())
        frame.putU64(9, offset)
        synchronized(writeLock) { output.write(frame, 0, BINARY_ROOM + length) }
    }

    private fun writeLoop() {
        try {
            var nextPing = System.nanoTime()
            while (!closed.get()) {
                val wait = nextPing - System.nanoTime()
                val item = if (wait > 0) queue.poll(wait, TimeUnit.NANOSECONDS) else null
                when {
                    item === FINISH -> return close("closed")
                    item != null -> writeText(item as String)
                    else -> {
                        nextPing = System.nanoTime() + PING_MS * 1_000_000L
                        writeText(Json.write(mapOf("t" to "ping", "id" to pingId++, "us" to nowUs())))
                    }
                }
            }
        } catch (e: IOException) {
            close(e.message ?: "write failed")
        } catch (_: InterruptedException) {
            Log.d(TAG, "writer stopped")
        }
    }

    private fun writeText(text: String) {
        val body = text.toByteArray()
        val frame = ByteArray(5 + body.size)
        frame.putU32(0, 1 + body.size)
        frame[4] = 1
        System.arraycopy(body, 0, frame, 5, body.size)
        synchronized(writeLock) {
            output.write(frame)
            output.flush()
        }
    }

    private fun readLoop() {
        var buffer = ByteArray(16 * 1024)
        try {
            while (!closed.get()) {
                val length = input.readInt()
                if (length < 1 || length > if (trusted) MAX_FRAME else MAX_UNTRUSTED) throw IOException("bad frame length $length")
                val type = input.readUnsignedByte()
                val size = length - 1
                if (buffer.size < size) buffer = ByteArray(size)
                input.readFully(buffer, 0, size)
                when (type) {
                    1 -> onText(buffer, size)
                    2 -> if (trusted && size >= 12)
                        listener?.onBinary(buffer.u32(0).toLong() and 0xFFFFFFFFL, buffer.u64(4), buffer, 12, size - 12)
                }
            }
        } catch (_: SocketTimeoutException) {
            close(if (trusted) SILENT else "没有在 90 秒内完成配对")
        } catch (e: IOException) {
            close(e.message ?: "connection closed")
        } catch (e: Exception) {
            Log.e(TAG, "message handler failed", e)
            close("internal error")
        }
    }

    private fun onText(buffer: ByteArray, size: Int) {
        val message = try {
            Json.parseObject(buffer, 0, size)
        } catch (e: Json.ParseException) {
            throw IOException("bad message: ${e.message}")
        }
        when (message.str("t")) {
            "ping" -> if (trusted) send("pong", "id" to message["id"], "us" to message["us"])
            "pong" -> message.long("us")?.let { sent ->
                val rtt = nowUs() - sent
                if (rtt in 0..10_000_000) rttUs = if (rttUs == 0L || rtt < rttUs) rtt else (rttUs * 3 + rtt) / 4
            }
            else -> listener?.onMessage(message)
        }
    }

    /** Sends what is queued, then closes. */
    fun finish() {
        if (!queue.offer(FINISH)) close("closed")
    }

    fun close(reason: String) {
        if (!closed.compareAndSet(false, true)) return
        writer.interrupt()
        // Closing TLS writes to the network, which must not happen on the caller's (perhaps the UI) thread.
        Thread({
            try {
                socket.close()
            } catch (e: IOException) {
                Log.d(TAG, "close: ${e.message}")
            }
            listener?.onClosed(reason)
        }, "lumio-close").start()
    }

    companion object {
        private const val TAG = "Control"
        private val FINISH = Any()
        private const val PING_MS = 2_000L
        private const val SILENCE_MS = 8_000
        private const val PAIRING_MS = 90_000
        private const val MAX_FRAME = 16 * 1024 * 1024
        private const val MAX_UNTRUSTED = 64 * 1024
        const val SILENT = "对方没有回应"
        /** Bytes that [sendBinary] needs before the data. */
        const val BINARY_ROOM = 17
        const val BINARY_CHUNK = 256 * 1024
    }
}
