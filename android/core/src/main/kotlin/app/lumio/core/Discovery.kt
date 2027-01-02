package app.lumio.core

import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.util.concurrent.ConcurrentHashMap

data class Announcement(
    val id: String, val fingerprint: String, val name: String, val kind: DeviceKind, val port: Int,
    val host: Boolean, val mac: String?, val os: String, val busy: Boolean, val address: String, val seenMs: Long,
)

/** Finds devices with UDP broadcasts. It only fills lists: nothing is trusted because of it. */
class Discovery(
    private val self: () -> JsonObject,
    private val port: Int = DISCOVERY_PORT,
    private val onChanged: () -> Unit,
) {
    private val found = ConcurrentHashMap<String, Announcement>()
    @Volatile private var socket: DatagramSocket? = null
    private var threads = emptyList<Thread>()

    fun devices(): List<Announcement> {
        val limit = nowMs() - OFFLINE_MS
        return found.values.filter { it.seenMs >= limit }
    }

    val running: Boolean get() = socket != null

    @Synchronized
    fun start() {
        if (socket != null) return
        val s = DatagramSocket(null)
        s.reuseAddress = true
        s.broadcast = true
        try {
            s.bind(InetSocketAddress(port))
        } catch (e: IOException) {
            // Announcements cannot be heard then, but answers to our own queries still can.
            Log.w(TAG, "port $port is taken, using a free one", e)
            s.bind(InetSocketAddress(0))
        }
        socket = s
        threads = listOf(
            Thread({ receive(s) }, "lumio-discovery"),
            Thread({ announce(s) }, "lumio-announce"),
        ).onEach { it.isDaemon = true; it.start() }
        query()
    }

    @Synchronized
    fun stop() {
        val s = socket ?: return
        socket = null
        val old = threads
        Thread({
            broadcast(s, self() + ("t" to "bye"))
            s.close()
            old.forEach { it.interrupt() }
        }, "lumio-bye").start()
    }

    /** Asks everyone to answer. Does not block. */
    fun query() = async { broadcast(it, mapOf("m" to "lumio", "v" to PROTOCOL_VERSION, "t" to "who")) }

    /** Tells everyone about a change at once. */
    fun announceNow() = async { broadcast(it, self()) }

    private fun async(work: (DatagramSocket) -> Unit) {
        val s = socket ?: return
        Thread({ work(s) }, "lumio-discovery-send").start()
    }

    private fun announce(s: DatagramSocket) {
        var known = devices().size
        while (socket === s) {
            broadcast(s, self())
            try {
                Thread.sleep(INTERVAL_MS)
            } catch (_: InterruptedException) {
                return
            }
            val now = devices().size
            if (now != known) onChanged()
            known = now
            found.values.removeIf { nowMs() - it.seenMs > 60_000 }
        }
    }

    private fun receive(s: DatagramSocket) {
        val packet = DatagramPacket(ByteArray(2048), 2048)
        while (socket === s) {
            try {
                packet.length = 2048
                s.receive(packet)
                handle(s, packet)
            } catch (e: IOException) {
                if (socket !== s) return
                Log.d(TAG, "receive: ${e.message}")
                Thread.sleep(200)
            }
        }
    }

    /**
     * A session of ours with this device is over, so it is not in use any more. Its own word follows within moments; whoever else uses it makes it busy
     * again with that.
     */
    fun free(fingerprint: String) {
        found.computeIfPresent(fingerprint) { _, a -> if (a.busy) a.copy(busy = false) else a }
    }

    private fun handle(s: DatagramSocket, packet: DatagramPacket) {
        val o = try {
            Json.parseObject(packet.data, packet.offset, packet.length)
        } catch (_: Json.ParseException) {
            return // Someone else's traffic on this port.
        }
        if (o.str("m") != "lumio" || (o.int("v") ?: 0) < 1) return
        when (o.str("t")) {
            "who" -> reply(s, packet.address, packet.port)
            "here" -> hear(o, packet.address)
            "bye" -> o.str("fp")?.let { fp ->
                val known = found[fp]
                // Only the device itself can say goodbye for itself.
                if (known != null && known.address == packet.address.hostAddress) {
                    found.remove(fp)
                    onChanged()
                }
            }
        }
    }

    internal fun hear(o: JsonObject, from: InetAddress) {
        val a = parse(o, from) ?: return
        if (a.fingerprint == self().str("fp")) return
        val old = found.put(a.fingerprint, a)
        if (old == null || old.copy(seenMs = a.seenMs) != a || a.seenMs - old.seenMs > OFFLINE_MS) onChanged()
    }

    private fun parse(o: JsonObject, from: InetAddress): Announcement? {
        val fp = o.str("fp")?.takeIf { TrustStore.FINGERPRINT.matches(it) } ?: return null
        val id = Identity.deviceId(fp)
        if (o.str("id") != id) return null
        val port = o.int("port")?.takeIf { it in 1..65535 } ?: return null
        return Announcement(
            id, fp, cleanName(o.str("name"), id), DeviceKind.of(o.str("kind")), port, o.bool("host") ?: false,
            o.str("mac")?.takeIf { WakeOnLan.parse(it) != null }, o.str("os").orEmpty().take(40), o.bool("busy") ?: false,
            from.hostAddress ?: return null, nowMs(),
        )
    }

    private fun reply(s: DatagramSocket, address: InetAddress, port: Int) = send(s, Json.write(self()).toByteArray(), address, port)

    private fun broadcast(s: DatagramSocket, message: JsonObject) {
        val data = Json.write(message).toByteArray()
        for (address in broadcastAddresses()) send(s, data, address, port)
    }

    private fun send(s: DatagramSocket, data: ByteArray, address: InetAddress, port: Int) {
        if (data.size > 1200) return Log.w(TAG, "announcement too long")
        try {
            s.send(DatagramPacket(data, data.size, address, port))
        } catch (e: IOException) {
            // Normal while Wi-Fi changes: one interface has no route yet.
            Log.d(TAG, "send to ${address.hostAddress}: ${e.message}")
        }
    }

    companion object {
        private const val TAG = "Discovery"
        private const val INTERVAL_MS = 3_000L
        const val OFFLINE_MS = 10_000L

        private fun nowMs() = System.nanoTime() / 1_000_000

        fun cleanName(name: String?, fallback: String): String =
            name.orEmpty().filter { !it.isISOControl() }.trim().take(40).ifEmpty { fallback }

        fun broadcastAddresses(): Set<InetAddress> {
            val out = linkedSetOf<InetAddress>(InetAddress.getByAddress(byteArrayOf(-1, -1, -1, -1)))
            try {
                for (nic in NetworkInterface.getNetworkInterfaces()) {
                    if (!nic.isUp || nic.isLoopback) continue
                    nic.interfaceAddresses.forEach { a -> a.broadcast?.let(out::add) }
                }
            } catch (e: IOException) {
                Log.d(TAG, "interfaces: ${e.message}")
            }
            return out
        }

        fun localAddresses(): List<Inet4Address> = try {
            NetworkInterface.getNetworkInterfaces().asSequence().filter { it.isUp && !it.isLoopback && !it.isVirtual }
                .flatMap { it.inetAddresses.asSequence() }.filterIsInstance<Inet4Address>().filter { it.isSiteLocalAddress }.toList()
        } catch (e: IOException) {
            Log.d(TAG, "interfaces: ${e.message}")
            emptyList()
        }
    }
}

object WakeOnLan {
    fun parse(mac: String?): ByteArray? {
        val parts = mac?.split(':', '-') ?: return null
        if (parts.size != 6) return null
        val bytes = ByteArray(6)
        for (i in 0 until 6) {
            if (parts[i].length != 2) return null
            bytes[i] = (parts[i].toIntOrNull(16) ?: return null).toByte()
        }
        return bytes.takeIf { b -> b.any { it.toInt() != 0 } }
    }

    fun packet(mac: ByteArray): ByteArray = ByteArray(102) { if (it < 6) -1 else mac[(it - 6) % 6] }

    /** Sends the magic packet three times to every subnet, on the two usual ports. Blocks briefly. */
    fun wake(mac: ByteArray) {
        val data = packet(mac)
        DatagramSocket().use { s ->
            s.broadcast = true
            repeat(3) { round ->
                if (round > 0) Thread.sleep(120)
                for (address in Discovery.broadcastAddresses()) for (port in intArrayOf(9, 7)) try {
                    s.send(DatagramPacket(data, data.size, address, port))
                } catch (e: IOException) {
                    Log.d("Wake", "${address.hostAddress}: ${e.message}")
                }
            }
        }
    }
}
