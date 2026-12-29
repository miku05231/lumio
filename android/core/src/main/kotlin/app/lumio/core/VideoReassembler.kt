package app.lumio.core

import java.util.ArrayDeque

/** A whole frame. [data] belongs to the receiver of the callback only until it returns. */
class CompletedFrame {
    var data = ByteArray(0)
    var size = 0
    var index = 0
    var keyFrame = false
    var captureUs = 0
    var hostUs = 0L
    var firstPacketUs = 0L
    var completeUs = 0L
}

/**
 * Puts frames together again from datagram payloads that may be lost, late, reordered or hostile.
 * Frames come out strictly in order, and never one whose reference is missing.
 */
class VideoReassembler(private val output: Output) {
    interface Output {
        fun onFrame(frame: CompletedFrame)
        fun onNack(payload: ByteArray, length: Int)
        fun onKeyFrameNeeded(lastGood: Int)
    }

    private class Frame {
        var index = 0
        var known = false
        var size = 0
        var shardSize = 0
        var total = 0
        var blocks = 0
        var parityStride = 0
        var keyFrame = false
        var captureUs = 0
        var hostUs = 0L
        var firstPacketUs = 0L
        var lastPacketUs = 0L
        var completeUs = 0L
        var blocksDone = 0
        var lastBlock = 0
        var lastShard = 0
        var overtakenUs = 0L
        var newerCompleteUs = 0L
        var nackRounds = 0
        var nackUs = 0L
        var buffer = ByteArray(64 * 1024)
        var parityBuffer = ByteArray(0)
        var present = BooleanArray(256)
        val got = IntArray(256)
        val parity = IntArray(256)
        val done = BooleanArray(256)
        /** When the end of the block was seen while shards were still missing. */
        val passedUs = LongArray(256)
        val complete get() = known && blocksDone == blocks

        fun reset(index: Int) {
            this.index = index
            known = false
            blocksDone = 0
            completeUs = 0
            overtakenUs = 0
            newerCompleteUs = 0
            nackRounds = 0
            nackUs = 0
            firstPacketUs = 0
            lastPacketUs = 0
            lastBlock = 0
            lastShard = -1
        }
    }

    /** Frames nextIndex .. nextIndex + frames.size - 1, without holes. */
    private val frames = ArrayDeque<Frame>()
    private val free = ArrayDeque<Frame>()
    private val out = CompletedFrame()
    private val nack = ByteArray(6 + 255)
    private var nextIndex = 0
    private var lastGood = -1
    private var waitingForKey = true
    private var started = false
    private var keyAskedUs = 0L

    @Volatile var rttUs = 5_000L
    @Volatile var frameUs = 16_667L

    var framesOk = 0L; private set
    var framesLost = 0L; private set
    var recovered = 0L; private set
    var malformed = 0L; private set
    var nacksSent = 0L; private set

    /** True while something may have to happen without a new datagram: call [tick] about every 2 ms then. */
    val needsTick: Boolean
        @Synchronized get() = frames.isNotEmpty() || (waitingForKey && started)

    /** The decoder lost its state: skip to the next key frame. */
    @Synchronized
    fun requireKeyFrame(nowUs: Long) {
        waitingForKey = true
        started = true
        askForKey(nowUs)
    }

    @Synchronized
    fun onPayload(p: ByteArray, length: Int, nowUs: Long) {
        if (length <= ShardLayout.HEADER) return bad()
        val index = p.u32(0)
        val size = p.u32(4)
        val block = p.u8(15)
        val blocks = p.u8(16)
        val shard = p.u8(17)
        val data = p.u8(18)
        val parity = p.u8(19)
        val shardSize = p.u16(20)
        if (index < 0 || size !in 1..ShardLayout.MAX_FRAME || shardSize == 0 || length != ShardLayout.HEADER + shardSize) return bad()
        val total = ShardLayout.totalShards(size, shardSize)
        if (blocks == 0 || block >= blocks || blocks != ShardLayout.blockCount(total) || data == 0 || data + parity > 255 ||
            shard >= data + parity || data != ShardLayout.dataShards(total, blocks, block)
        ) return bad()
        started = true
        if (index < nextIndex) return

        if (index - nextIndex >= frames.size + MAX_PENDING) {
            // A long outage. Nothing in between can be finished any more.
            framesLost += index - nextIndex
            while (frames.isNotEmpty()) recycle(frames.pollFirst()!!)
            nextIndex = index
            waitingForKey = true
        }
        while (index - nextIndex >= frames.size) {
            val fresh = free.poll() ?: Frame()
            fresh.reset(nextIndex + frames.size)
            frames.addLast(fresh)
        }
        var frame: Frame? = null
        for (f in frames) {
            if (f.index == index) frame = f
            else if (f.index < index && f.overtakenUs == 0L) f.overtakenUs = nowUs
        }
        frame!!
        if (!frame.known) begin(frame, p, size, shardSize, total, blocks, parity, nowUs)
        else if (frame.size != size || frame.shardSize != shardSize) return bad()
        if (parity > frame.parityStride) return bad()
        frame.lastPacketUs = nowUs
        if (block > frame.lastBlock || (block == frame.lastBlock && shard > frame.lastShard)) {
            frame.lastBlock = block
            frame.lastShard = shard
        }
        if (!frame.done[block]) store(frame, p, block, shard, data, parity, nowUs)
        advance(nowUs)
        sendNacks(nowUs)
    }

    private fun bad() {
        malformed++
    }

    private fun begin(f: Frame, p: ByteArray, size: Int, shardSize: Int, total: Int, blocks: Int, parity: Int, nowUs: Long) {
        f.known = true
        f.size = size
        f.shardSize = shardSize
        f.total = total
        f.blocks = blocks
        // Blocks differ by at most one data shard, so their parity differs by at most one too.
        f.parityStride = minOf(255, parity + 1)
        f.captureUs = p.u32(8)
        f.hostUs = p.u16(12) * 10L
        f.keyFrame = p.u8(14) and 1 != 0
        f.firstPacketUs = nowUs
        if (f.buffer.size < total * shardSize) f.buffer = ByteArray(total * shardSize * 5 / 4)
        val parityBytes = blocks * f.parityStride * shardSize
        if (f.parityBuffer.size < parityBytes) f.parityBuffer = ByteArray(parityBytes)
        if (f.present.size < blocks * 256) f.present = BooleanArray(blocks * 256)
        java.util.Arrays.fill(f.present, 0, blocks * 256, false)
        java.util.Arrays.fill(f.got, 0, blocks, 0)
        java.util.Arrays.fill(f.parity, 0, blocks, 0)
        java.util.Arrays.fill(f.done, 0, blocks, false)
        java.util.Arrays.fill(f.passedUs, 0, blocks, 0)
    }

    private fun store(f: Frame, p: ByteArray, block: Int, shard: Int, data: Int, parity: Int, nowUs: Long) {
        val flag = block * 256 + shard
        if (f.present[flag]) return
        f.present[flag] = true
        f.parity[block] = parity
        val size = f.shardSize
        val first = ShardLayout.firstShard(f.total, f.blocks, block) * size
        val parityAt = block * f.parityStride * size
        if (shard < data) System.arraycopy(p, ShardLayout.HEADER, f.buffer, first + shard * size, size)
        else System.arraycopy(p, ShardLayout.HEADER, f.parityBuffer, parityAt + (shard - data) * size, size)
        if (++f.got[block] < data) return
        val rebuilt = ReedSolomon.reconstruct(f.buffer, first, f.parityBuffer, parityAt, f.present, block * 256, data, parity, size)
        if (rebuilt < 0) return
        recovered += rebuilt
        f.done[block] = true
        if (++f.blocksDone == f.blocks) {
            f.completeUs = nowUs
            for (other in frames) if (other.index < f.index && other.newerCompleteUs == 0L) other.newerCompleteUs = nowUs
        }
    }

    /** Hands out what is ready and gives up what can no longer make it. */
    private fun advance(nowUs: Long) {
        while (true) {
            val f = frames.peekFirst() ?: break
            if (f.complete) {
                if (waitingForKey && !f.keyFrame) framesLost++ else deliver(f)
                drop()
                continue
            }
            val key = frames.firstOrNull { it.complete && it.keyFrame }
            if (key != null) {
                // A finished key frame makes everything before it worthless.
                framesLost += key.index - nextIndex
                while (nextIndex < key.index) drop()
                continue
            }
            val useless = waitingForKey && f.known && !f.keyFrame && frames.size > 1
            val late = f.newerCompleteUs != 0L && nowUs - f.newerCompleteUs >= maxOf(2 * frameUs, 3 * rttUs)
            if (!useless && !late && frames.size <= MAX_PENDING) break
            framesLost++
            drop()
            waitingForKey = true
        }
        if (waitingForKey && started && nowUs - keyAskedUs >= maxOf(100_000L, 2 * rttUs + 2 * frameUs)) {
            val keyOnItsWay = frames.any { it.known && it.keyFrame }
            if (!keyOnItsWay) askForKey(nowUs)
        }
    }

    private fun askForKey(nowUs: Long) {
        if (keyAskedUs != 0L && nowUs - keyAskedUs < 100_000L) return
        keyAskedUs = nowUs
        output.onKeyFrameNeeded(lastGood)
    }

    private fun deliver(f: Frame) {
        out.data = f.buffer
        out.size = f.size
        out.index = f.index
        out.keyFrame = f.keyFrame
        out.captureUs = f.captureUs
        out.hostUs = f.hostUs
        out.firstPacketUs = f.firstPacketUs
        out.completeUs = f.completeUs
        framesOk++
        lastGood = f.index
        waitingForKey = false
        output.onFrame(out)
    }

    private fun drop() {
        recycle(frames.pollFirst()!!)
        nextIndex++
    }

    private fun recycle(f: Frame) {
        if (free.size < 16) free.push(f)
    }

    @Synchronized
    fun tick(nowUs: Long) {
        advance(nowUs)
        sendNacks(nowUs)
    }

    private fun sendNacks(nowUs: Long) {
        for (f in frames) {
            if (f.complete || f.nackRounds >= 2) continue
            if (f.nackRounds == 1 && nowUs - f.nackUs < maxOf(rttUs * 3 / 2, 4_000L)) continue
            // Neighbouring datagrams may swap places, so a newer frame gets a moment before it counts as proof.
            val overtaken = f.overtakenUs != 0L && nowUs - f.overtakenUs >= REORDER_US
            var asked = false
            if (!f.known) {
                if (!overtaken) continue
                // Not even the shape is known. The first shards carry it.
                nack[6] = 0
                nack[7] = 1
                emit(f.index, 0, 2)
                asked = true
            } else {
                val stalled = f.lastPacketUs != 0L && nowUs - f.lastPacketUs >= maxOf(frameUs / 2, 6_000L)
                for (b in 0 until f.blocks) {
                    if (f.done[b]) continue
                    val data = ShardLayout.dataShards(f.total, f.blocks, b)
                    val all = data + if (f.got[b] > 0) f.parity[b] else 0
                    if (f.passedUs[b] == 0L && (f.lastBlock > b || (f.lastBlock == b && f.lastShard >= all - 1 && f.got[b] > 0))) f.passedUs[b] = nowUs
                    val passed = f.passedUs[b] != 0L && nowUs - f.passedUs[b] >= REORDER_US
                    if (!passed && !overtaken && !stalled) continue
                    val want = data - f.got[b] + 1
                    var n = 0
                    for (s in 0 until data) {
                        if (n == want || n == 255) break
                        if (!f.present[b * 256 + s]) nack[6 + n++] = s.toByte()
                    }
                    if (n > 0) {
                        emit(f.index, b, n)
                        asked = true
                    }
                }
            }
            if (asked) {
                f.nackRounds++
                f.nackUs = nowUs
            }
        }
    }

    private fun emit(index: Int, block: Int, count: Int) {
        nack.putU32(0, index)
        nack[4] = block.toByte()
        nack[5] = count.toByte()
        nacksSent++
        output.onNack(nack, 6 + count)
    }

    private companion object {
        const val MAX_PENDING = 24
        const val REORDER_US = 1_000L
    }
}
