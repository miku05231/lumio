package app.lumio.core

/** Systematic Reed-Solomon over GF(2^8), polynomial 0x11D, Cauchy parity: coefficient(r, c) = inv((255 - r) XOR c). */
object ReedSolomon {
    /** MUL[a * 256 + b] = a * b. One flat table keeps the inner loop to a single lookup. */
    private val MUL = ByteArray(65536)
    private val INV = IntArray(256)

    init {
        val exp = IntArray(512)
        val log = IntArray(256)
        var x = 1
        for (i in 0 until 255) {
            exp[i] = x
            log[x] = i
            x = x shl 1
            if (x and 0x100 != 0) x = x xor 0x11D
        }
        for (i in 255 until 512) exp[i] = exp[i - 255]
        for (a in 1..255) {
            for (b in 1..255) MUL[a * 256 + b] = exp[log[a] + log[b]].toByte()
            INV[a] = exp[255 - log[a]]
        }
    }

    fun coefficient(row: Int, column: Int): Int = INV[(255 - row) xor column]

    private fun mul(a: Int, b: Int): Int = MUL[a * 256 + b].toInt() and 0xFF

    private fun addScaled(k: Int, src: ByteArray, srcAt: Int, dst: ByteArray, dstAt: Int, length: Int) {
        if (k == 0) return
        val mul = MUL
        val row = k shl 8
        for (i in 0 until length) {
            dst[dstAt + i] = (dst[dstAt + i].toInt() xor mul[row or (src[srcAt + i].toInt() and 0xFF)].toInt()).toByte()
        }
    }

    /** Computes parity shard [row] of [data] shards that lie one after another in [src]. */
    fun parity(row: Int, src: ByteArray, srcAt: Int, data: Int, shardSize: Int, dst: ByteArray, dstAt: Int) {
        java.util.Arrays.fill(dst, dstAt, dstAt + shardSize, 0)
        for (c in 0 until data) addScaled(coefficient(row, c), src, srcAt + c * shardSize, dst, dstAt, shardSize)
    }

    /**
     * Rebuilds the missing data shards of one block in place.
     * [present] at [presentAt] holds data + parity flags; parity shard r lies at [parityAt] + r * shardSize.
     * Returns the number of rebuilt shards, or -1 when there are not enough shards.
     */
    fun reconstruct(
        buffer: ByteArray, bufferAt: Int, parityBuffer: ByteArray, parityAt: Int,
        present: BooleanArray, presentAt: Int, data: Int, parity: Int, shardSize: Int,
    ): Int {
        var missing = 0
        for (c in 0 until data) if (!present[presentAt + c]) missing++
        if (missing == 0) return 0
        val holes = IntArray(missing)
        var n = 0
        for (c in 0 until data) if (!present[presentAt + c]) holes[n++] = c
        val rows = IntArray(missing)
        n = 0
        for (r in 0 until parity) if (n < missing && present[presentAt + data + r]) rows[n++] = r
        if (n < missing) return -1

        // Remove the known shards from the parity: what is left depends on the holes only.
        val rest = ByteArray(missing * shardSize)
        for (i in 0 until missing) {
            System.arraycopy(parityBuffer, parityAt + rows[i] * shardSize, rest, i * shardSize, shardSize)
            for (c in 0 until data) if (present[presentAt + c])
                addScaled(coefficient(rows[i], c), buffer, bufferAt + c * shardSize, rest, i * shardSize, shardSize)
        }
        val inverse = invert(Array(missing) { i -> IntArray(missing) { j -> coefficient(rows[i], holes[j]) } })
        for (j in 0 until missing) {
            val at = bufferAt + holes[j] * shardSize
            java.util.Arrays.fill(buffer, at, at + shardSize, 0)
            for (i in 0 until missing) addScaled(inverse[j][i], rest, i * shardSize, buffer, at, shardSize)
        }
        return missing
    }

    /** Gauss-Jordan. A square part of a Cauchy matrix always has an inverse. */
    private fun invert(m: Array<IntArray>): Array<IntArray> {
        val n = m.size
        val out = Array(n) { i -> IntArray(n) { j -> if (i == j) 1 else 0 } }
        for (col in 0 until n) {
            var pivot = col
            while (m[pivot][col] == 0) pivot++
            if (pivot != col) {
                val t = m[pivot]; m[pivot] = m[col]; m[col] = t
                val o = out[pivot]; out[pivot] = out[col]; out[col] = o
            }
            val k = INV[m[col][col]]
            for (j in 0 until n) {
                m[col][j] = mul(m[col][j], k)
                out[col][j] = mul(out[col][j], k)
            }
            for (row in 0 until n) {
                val f = m[row][col]
                if (row == col || f == 0) continue
                for (j in 0 until n) {
                    m[row][j] = m[row][j] xor mul(f, m[col][j])
                    out[row][j] = out[row][j] xor mul(f, out[col][j])
                }
            }
        }
        return out
    }
}

/** How a frame is cut into shards and blocks (PROTOCOL 4.2). Both sides compute the same layout from the header. */
object ShardLayout {
    const val HEADER = 22
    const val MAX_BLOCK_DATA = 160
    const val MAX_FRAME = 24 * 1024 * 1024

    fun totalShards(frameSize: Int, shardSize: Int): Int = (frameSize + shardSize - 1) / shardSize
    fun blockCount(totalShards: Int): Int = (totalShards + MAX_BLOCK_DATA - 1) / MAX_BLOCK_DATA
    fun dataShards(totalShards: Int, blockCount: Int, block: Int): Int =
        totalShards / blockCount + if (block < totalShards % blockCount) 1 else 0
    fun firstShard(totalShards: Int, blockCount: Int, block: Int): Int =
        block * (totalShards / blockCount) + minOf(block, totalShards % blockCount)

    fun parityShards(data: Int, totalShards: Int, fecPercent: Int): Int {
        val least = if (totalShards > 1) 2 else 1
        return maxOf(least, (data * fecPercent + 99) / 100).coerceAtMost(255 - data)
    }
}
