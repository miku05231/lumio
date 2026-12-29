package app.lumio.core

import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.PortUnreachableException
import java.net.StandardSocketOptions
import java.nio.ByteBuffer
import java.nio.channels.ClosedChannelException
import java.nio.channels.DatagramChannel
import java.util.concurrent.locks.LockSupport

data class DecoderStats(val decodeMs: Double = 0.0, val renderMs: Double = 0.0, val fps: Double = 0.0, val queued: Int = 0, val name: String = "")

/** Decodes and shows video. [onFrame] comes from the network thread and must copy what it keeps. */
interface VideoSink {
    fun configure(format: VideoFormat)
    fun onFrame(frame: CompletedFrame)
    fun stats(): DecoderStats
    fun stop()
    /** Set by the session: the decoder lost its reference. */
    var onKeyFrameNeeded: () -> Unit
}

/** Plays what an [AudioReceiver] produces, on its own thread. */
interface AudioSink {
    fun start(source: AudioReceiver)
    fun stop()
    val deviceMs: Double
}

data class MediaTotals(
    val framesOk: Long, val framesLost: Long, val shardsLost: Long, val shardsTotal: Long, val recovered: Long,
    val bytes: Long, val hostMs: Double, val assembleMs: Double,
)

/** The UDP side of a viewer: receives video and audio, sends input, hello and nacks. */
class ViewerMedia(
    host: InetAddress, port: Int, streamId: Int, key: ByteArray, salt: ByteArray,
    private val video: VideoSink, private val audio: AudioReceiver?,
    private val onKeyFrameNeeded: (lastGood: Int) -> Unit,
    private val onFirstFrame: () -> Unit,
) {
    private val channel = DatagramChannel.open().apply {
        setOption(StandardSocketOptions.SO_RCVBUF, 4 * 1024 * 1024)
        connect(InetSocketAddress(host, port))
    }
    private val opener = DatagramOpener(key, salt, Wire.HOST_TO_VIEWER, streamId)
    private val inputSealer = DatagramSealer(key, salt, Wire.INPUT, Wire.VIEWER_TO_HOST, streamId)
    private val helloSealer = DatagramSealer(key, salt, Wire.HELLO, Wire.VIEWER_TO_HOST, streamId)
    private val nackSealer = DatagramSealer(key, salt, Wire.NACK, Wire.VIEWER_TO_HOST, streamId)
    private val nackBuffer = ByteArray(1500)
    private val reassembler = VideoReassembler(Output())
    private val receiver = Thread({ receiveLoop() }, "lumio-media-rx")
    private val ticker = Thread({ tickLoop() }, "lumio-media-tick")
    private val sender = Thread({ sendLoop() }, "lumio-media-tx")
    @Volatile private var closed = false
    @Volatile private var woken = false
    @Volatile private var gotVideo = false
    private var reportedFirst = false

    val input = InputEncoder { woken = true; LockSupport.unpark(sender) }

    // Written by the receiving thread only.
    private var bytes = 0L
    private var topSeq = -1L
    private var received = 0L
    private var hostUsSum = 0L
    private var assembleUsSum = 0L
    private var timed = 0L

    fun setTiming(rttUs: Long, fps: Int) {
        if (rttUs > 0) reassembler.rttUs = rttUs
        reassembler.frameUs = 1_000_000L / fps.coerceIn(1, 480)
    }

    fun start() {
        for (t in listOf(receiver, ticker, sender)) {
            t.isDaemon = true
            t.priority = Thread.MAX_PRIORITY
            t.start()
        }
    }

    fun close() {
        if (closed) return
        closed = true
        LockSupport.unpark(sender)
        LockSupport.unpark(ticker)
        try {
            channel.close()
        } catch (e: IOException) {
            Log.d(TAG, "close: ${e.message}")
        }
    }

    fun requireKeyFrame() = reassembler.requireKeyFrame(nowUs())

    private inner class Output : VideoReassembler.Output {
        override fun onFrame(frame: CompletedFrame) {
            hostUsSum += frame.hostUs
            assembleUsSum += frame.completeUs - frame.firstPacketUs
            timed++
            video.onFrame(frame)
            if (!reportedFirst) {
                reportedFirst = true
                onFirstFrame()
            }
        }

        override fun onNack(payload: ByteArray, length: Int) {
            // Always called under the reassembler's lock, so the sealer needs none of its own.
            transmit(nackBuffer, nackSealer.seal(payload, 0, length, nackBuffer))
        }

        override fun onKeyFrameNeeded(lastGood: Int) = this@ViewerMedia.onKeyFrameNeeded(lastGood)
    }

    private fun transmit(data: ByteArray, length: Int) {
        try {
            channel.write(ByteBuffer.wrap(data, 0, length))
        } catch (_: ClosedChannelException) {
            closed = true
        } catch (e: IOException) {
            // The network is changing or the port is not open yet; the control connection decides when to give up.
            Log.d(TAG, "send: ${e.message}")
        }
    }

    private fun receiveLoop() {
        val datagram = ByteArray(2048)
        val wrapped = ByteBuffer.wrap(datagram)
        val payload = ByteArray(2048)
        while (!closed) {
            val length = try {
                wrapped.clear()
                channel.read(wrapped)
            } catch (_: ClosedChannelException) {
                return
            } catch (_: PortUnreachableException) {
                Thread.sleep(20)
                continue
            } catch (e: IOException) {
                if (closed) return
                Log.w(TAG, "receive", e)
                Thread.sleep(50)
                continue
            }
            if (inboundFilter?.invoke(datagram, length) == false) continue
            val size = opener.open(datagram, length, payload)
            if (size < 0) continue
            val now = nowUs()
            bytes += length
            when (datagram.u8(0)) {
                Wire.VIDEO -> {
                    gotVideo = true
                    val seq = datagram.u32(4).toLong() and 0xFFFFFFFFL
                    // Far behind the newest one means a retransmission: that shard was lost the first time.
                    if (seq > topSeq) { topSeq = seq; received++ } else if (topSeq - seq < 16) received++
                    reassembler.onPayload(payload, size, now)
                    if (reassembler.needsTick) LockSupport.unpark(ticker)
                }
                Wire.AUDIO -> audio?.onPayload(payload, size, datagram.u32(4), now)
            }
        }
    }

    private fun tickLoop() {
        while (!closed) {
            if (reassembler.needsTick) {
                LockSupport.parkNanos(2_000_000)
                reassembler.tick(nowUs())
            } else {
                LockSupport.parkNanos(200_000_000)
            }
        }
    }

    private fun sendLoop() {
        val payload = ByteArray(InputEncoder.MAX_PAYLOAD)
        val datagram = ByteArray(1500)
        var helloAt = 0L
        var repeats = 0
        var repeatAt = Long.MAX_VALUE
        while (!closed) {
            woken = false
            var now = nowUs()
            // The host lets go of everything after 1.5 s of silence, so a held button must not hang on a single datagram.
            val gap = if (!gotVideo) 100_000 else if (input.holding) 250_000 else 1_000_000
            if (now >= helloAt || helloAt - now > gap) {
                transmit(datagram, helloSealer.seal(payload, 0, 0, datagram))
                helloAt = now + gap
            }
            var length = input.build(payload)
            if (length > 0) {
                transmit(datagram, inputSealer.seal(payload, 0, length, datagram))
                if (input.lastHadDiscrete || input.lastHadState) {
                    // The last event of a gesture has no successor that could repeat it, so it is repeated here.
                    repeats = 2
                    repeatAt = now + 8_000
                }
                if (input.moreQueued) continue
            } else if (now >= repeatAt) {
                length = input.build(payload, refresh = true)
                if (length > 0) transmit(datagram, inputSealer.seal(payload, 0, length, datagram))
                repeats--
                repeatAt = when {
                    repeats > 0 -> now + 20_000
                    input.padHeld -> now + 100_000
                    else -> Long.MAX_VALUE
                }
            }
            now = nowUs()
            val wait = minOf(helloAt, repeatAt) - now
            if (!woken && wait > 0) LockSupport.parkNanos(wait * 1000)
        }
    }

    /** Counters since the start; the session turns them into rates. */
    fun totals(): MediaTotals {
        val n = timed.coerceAtLeast(1)
        return MediaTotals(
            reassembler.framesOk, reassembler.framesLost, (topSeq + 1 - received).coerceAtLeast(0), topSeq + 1, reassembler.recovered,
            bytes, hostUsSum / 1000.0 / n, assembleUsSum / 1000.0 / n,
        ).also { hostUsSum = 0; assembleUsSum = 0; timed = 0 }
    }

    companion object {
        private const val TAG = "ViewerMedia"
        /** Network impairment for tests and the command-line node: false drops the datagram. Null in the app. */
        @Volatile var inboundFilter: ((ByteArray, Int) -> Boolean)? = null
    }
}
