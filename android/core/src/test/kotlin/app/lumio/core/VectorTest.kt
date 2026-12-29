package app.lumio.core

import java.io.File
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The vectors in docs/ were written by the Windows implementation. */
class VectorTest {
    private fun load(name: String) = Json.parseObject(File(System.getProperty("lumio.docs"), name).readText())
    @Suppress("UNCHECKED_CAST") private fun JsonObject.items(key: String) = list(key).map { it as JsonObject }.also { assertTrue("$key is empty", it.isNotEmpty()) }

    @Test fun fecArithmetic() {
        val v = load("fec-vectors.json")
        for (c in v.items("coefficients")) assertEquals(c.int("value"), ReedSolomon.coefficient(c.int("row")!!, c.int("column")!!))
    }

    @Test fun fecFrames() {
        var erasures = 0
        for (f in load("fec-vectors.json").items("frames")) {
            val name = f.str("name")
            val size = f.int("frameSize")!!
            val shard = f.int("shardSize")!!
            val total = ShardLayout.totalShards(size, shard)
            assertEquals(name, f.int("totalShards"), total)
            val blocks = ShardLayout.blockCount(total)
            assertEquals(name, f.int("blockCount"), blocks)
            val frame = f.str("frame")!!.hexToBytes().copyOf(total * shard)
            for (b in f.items("blocks")) {
                val block = b.int("block")!!
                val data = ShardLayout.dataShards(total, blocks, block)
                val first = ShardLayout.firstShard(total, blocks, block)
                assertEquals(name, b.int("firstShard"), first)
                assertEquals(name, b.int("dataShards"), data)
                val parity = ShardLayout.parityShards(data, total, f.int("fecPercent")!!)
                assertEquals(name, b.int("parityShards"), parity)
                val wanted = b.list("parity").map { (it as String).hexToBytes() }
                val got = ByteArray(parity * shard)
                for (r in 0 until parity) ReedSolomon.parity(r, frame, first * shard, data, shard, got, r * shard)
                wanted.forEachIndexed { r, w -> assertArrayEquals("$name block $block row $r", w, got.copyOfRange(r * shard, r * shard + shard)) }
                for (e in b.items("erasures")) {
                    val lost = e.list("lost").map { (it as Number).toInt() }
                    val present = BooleanArray(data + parity) { it !in lost }
                    val damaged = frame.clone()
                    for (l in lost) if (l < data) damaged.fill(0x55, (first + l) * shard, (first + l + 1) * shard)
                    val n = ReedSolomon.reconstruct(damaged, first * shard, got, 0, present, 0, data, parity, shard)
                    assertEquals("$name $lost", e.bool("recoverable"), n >= 0)
                    if (n >= 0) assertArrayEquals("$name $lost", frame, damaged)
                    erasures++
                }
            }
        }
        println("FEC vectors: $erasures erasure patterns")
    }

    @Test fun datagrams() {
        for (d in load("crypto-vectors.json").items("datagrams")) {
            val key = d.str("key")!!.hexToBytes()
            val salt = d.str("salt")!!.hexToBytes()
            val type = d.int("type")!!
            val dir = d.int("dir")!!
            val stream = d.int("streamId")!!
            val payload = d.str("payload")!!.hexToBytes()
            val datagram = d.str("datagram")!!.hexToBytes()
            val opener = DatagramOpener(key, salt, dir, stream)
            val out = ByteArray(2048)
            assertEquals(d.str("name"), payload.size, opener.open(datagram, datagram.size, out))
            assertArrayEquals(payload, out.copyOf(payload.size))
            assertEquals("duplicate", -1, opener.open(datagram, datagram.size, out))
            val seq = d.long("seq")!!
            if (seq < 100) {
                val sealer = DatagramSealer(key, salt, type, dir, stream)
                var n = 0
                for (i in 0..seq) n = if (i == seq) sealer.seal(payload, 0, payload.size, out) else { sealer.seal(payload, 0, 0, out); 0 }
                assertArrayEquals(d.str("name"), datagram, out.copyOf(n))
            }
        }
    }

    @Test fun pairingAndIds() {
        val v = load("crypto-vectors.json")
        for (p in v.items("pairing")) {
            val nv = p.str("viewerNonce")!!.hexToBytes()
            val nh = p.str("hostNonce")!!.hexToBytes()
            assertEquals(p.str("commitBase64"), Pairing.encode(Pairing.commitment(nv)))
            assertArrayEquals(nv, Pairing.decode(p.str("viewerNonceBase64"), 32))
            assertEquals(p.str("code"), Pairing.code(p.str("viewerFingerprint")!!.hexToBytes(), p.str("hostFingerprint")!!.hexToBytes(), nv, nh))
        }
        for (d in v.items("deviceIds")) assertEquals(d.str("deviceId"), Identity.deviceId(d.str("fingerprint")!!))
    }
}
