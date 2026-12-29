package app.lumio.core

import java.util.ArrayDeque

/**
 * Cuts encoded frames into protected, encrypted datagrams and keeps them for retransmission.
 * [send] belongs to one thread, [retransmit] may come from another. Buffers are recycled, so a running
 * stream does not allocate. Large frames are paced inside their interval instead of leaving as one burst,
 * which would overflow the queue of a Wi-Fi access point.
 */
class VideoSender(
    key: ByteArray, salt: ByteArray, streamId: Int, maxDatagram: Int,
    private val pause: (Long) -> Unit = { java.util.concurrent.locks.LockSupport.parkNanos(it) },
    private val transmit: (ByteArray, Int) -> Unit,
) {
    private class Sent {
        var index = 0
        var timeUs = 0L
        var count = 0
        var blockCount = 0
        val blockStart = IntArray(256)
        var datagrams = arrayOfNulls<ByteArray>(0)
        var lengths = IntArray(0)
    }

    private val shardSize = maxDatagram - Wire.OVERHEAD - ShardLayout.HEADER
    private val sealer = DatagramSealer(key, salt, Wire.VIDEO, Wire.HOST_TO_VIEWER, streamId)
    private val datagramSize = maxDatagram
    private val history = ArrayDeque<Sent>()
    private val freeRecords = ArrayDeque<Sent>()
    private val freeDatagrams = ArrayDeque<ByteArray>()
    private val plain = ByteArray(ShardLayout.HEADER + shardSize)
    private var padded = ByteArray(256 * 1024)
    private var nextIndex = 0

    var fecPercent = 10
        set(value) { field = value.coerceIn(5, 40) }
    @Volatile var frameIntervalUs = 16_667L
    @Volatile var bytesSent = 0L
        private set
    var framesSent = 0L
        private set
    var retransmitted = 0L
        private set

    init { require(maxDatagram in 576..1472) { "maxDatagram out of range" } }

    /** Sends one encoded frame. [captureUs] is the host clock at capture. Returns its frame index. */
    fun send(frame: ByteArray, offset: Int, size: Int, keyFrame: Boolean, captureUs: Long, nowUs: Long = nowUs()): Int {
        require(size in 1..ShardLayout.MAX_FRAME) { "frame size $size" }
        synchronized(history) { expire(nowUs) }
        val total = ShardLayout.totalShards(size, shardSize)
        val blocks = ShardLayout.blockCount(total)
        require(blocks <= 255) { "frame needs too many blocks" }
        val need = total * shardSize
        if (padded.size < need) padded = ByteArray(need * 5 / 4)
        System.arraycopy(frame, offset, padded, 0, size)
        java.util.Arrays.fill(padded, size, need, 0)

        val record = freeRecords.poll() ?: Sent()
        record.index = nextIndex++
        record.timeUs = nowUs
        record.count = 0
        record.blockCount = blocks
        val encode10 = ((nowUs - captureUs) / 10).coerceIn(0, 0xFFFF).toInt()

        // Half of the interval for sending leaves the other half for retransmissions and other traffic.
        val batches = total / BATCH
        val gapNanos = if (batches > 2) (frameIntervalUs * 500 / batches).coerceAtMost(1_000_000L) else 0L

        plain.putU32(0, record.index)
        plain.putU32(4, size)
        plain.putU32(8, captureUs.toInt())
        plain.putU16(12, encode10)
        plain[14] = if (keyFrame) 1 else 0
        plain[16] = blocks.toByte()
        plain.putU16(20, shardSize)
        for (block in 0 until blocks) {
            record.blockStart[block] = record.count
            val data = ShardLayout.dataShards(total, blocks, block)
            val parity = ShardLayout.parityShards(data, total, fecPercent)
            val first = ShardLayout.firstShard(total, blocks, block) * shardSize
            plain[15] = block.toByte()
            plain[18] = data.toByte()
            plain[19] = parity.toByte()
            for (shard in 0 until data + parity) {
                plain[17] = shard.toByte()
                if (shard < data) System.arraycopy(padded, first + shard * shardSize, plain, ShardLayout.HEADER, shardSize)
                else ReedSolomon.parity(shard - data, padded, first, data, shardSize, plain, ShardLayout.HEADER)
                val datagram = freeDatagrams.poll() ?: ByteArray(datagramSize)
                val length = sealer.seal(plain, 0, plain.size, datagram)
                if (record.count == record.datagrams.size) grow(record)
                record.datagrams[record.count] = datagram
                record.lengths[record.count++] = length
                transmit(datagram, length)
                bytesSent += length
                if (gapNanos > 0 && record.count % BATCH == 0) pause(gapNanos)
            }
        }
        record.blockStart[blocks] = record.count
        synchronized(history) { history.addLast(record) }
        framesSent++
        return record.index
    }

    /** Answers a nack payload: `u32 frame, u8 block, u8 count, count * u8 shard`. */
    fun retransmit(payload: ByteArray, length: Int): Unit = synchronized(history) {
        if (length < 6) return
        val index = payload.u32(0)
        val block = payload.u8(4)
        val count = payload.u8(5)
        if (length < 6 + count) return
        val record = history.firstOrNull { it.index == index } ?: return
        if (block >= record.blockCount) return
        val start = record.blockStart[block]
        val end = record.blockStart[block + 1]
        for (i in 0 until count) {
            val at = start + payload.u8(6 + i)
            if (at >= end) continue
            val datagram = record.datagrams[at] ?: continue
            transmit(datagram, record.lengths[at])
            bytesSent += record.lengths[at]
            retransmitted++
        }
    }

    private fun grow(record: Sent) {
        val size = maxOf(64, record.datagrams.size * 2)
        record.datagrams = record.datagrams.copyOf(size)
        record.lengths = record.lengths.copyOf(size)
    }

    private fun expire(nowUs: Long) {
        while (true) {
            val oldest = history.peekFirst() ?: return
            if (nowUs - oldest.timeUs < HISTORY_US) return
            history.pollFirst()
            for (i in 0 until oldest.count) {
                oldest.datagrams[i]?.let { if (freeDatagrams.size < MAX_FREE) freeDatagrams.push(it) }
                oldest.datagrams[i] = null
            }
            freeRecords.push(oldest)
        }
    }

    private companion object {
        const val HISTORY_US = 250_000L
        const val MAX_FREE = 4096
        const val BATCH = 24
    }
}
