package app.lumio.core

import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

/** What the node asks the app about. Read often, may change at any time. */
interface NodeConfig {
    val deviceName: String
    val kind: DeviceKind
    val os: String
    val mac: String? get() = null
    val allowClipboard: Boolean get() = true
    val allowFiles: Boolean get() = true
}

/** This device in the Lumio network: identity, discovery, incoming and outgoing connections, files. */
class LumioNode(
    folder: File,
    val config: NodeConfig,
    private val source: HostSource?,
    private val store: FileStore,
    provider: java.security.Provider? = null,
    private val controlPort: Int = CONTROL_PORT,
    internal val mediaPort: Int = MEDIA_PORT,
    discoveryPort: Int = DISCOVERY_PORT,
) {
    val identity: Identity = Identity.loadOrCreate(folder)
    val trust = TrustStore(File(folder, "devices.json"))
    internal val tls = Tls(identity, provider)
    private val discovery = Discovery(::announcement, discoveryPort) { publishDevices() }
    private val hub = source?.let { HostHub(this, it) }

    /** What this device lets a viewer do has changed during a session. */
    fun refreshCaps() { hub?.refreshCaps() }
    private val gate = PairingGate()

    private val _devices = MutableStateFlow<List<RemoteDevice>>(emptyList())
    private val publishing = Any()
    /** Connections that other devices have open here. */
    private val served = java.util.concurrent.ConcurrentHashMap.newKeySet<ControlConnection>()
    private val _host = MutableStateFlow(HostStatus())
    private val _pairing = MutableStateFlow<PairingRequest?>(null)
    private val _transfers = MutableStateFlow<List<FileProgress>>(emptyList())
    private val _notices = MutableSharedFlow<String>(extraBufferCapacity = 16)

    /** Paired and nearby devices, online ones first. */
    val devices: StateFlow<List<RemoteDevice>> = _devices.asStateFlow()
    val host: StateFlow<HostStatus> = _host.asStateFlow()
    /** Somebody wants to pair and waits for an answer. */
    val pairing: StateFlow<PairingRequest?> = _pairing.asStateFlow()
    /** Newest first. */
    val transfers: StateFlow<List<FileProgress>> = _transfers.asStateFlow()
    val notices: SharedFlow<String> = _notices.asSharedFlow()

    /** A trusted device asked for this screen while hosting was off. */
    var onCastWanted: (deviceName: String) -> Unit = {}

    /** One of those devices gave up or was let in. Gets the name of another one that still waits, or null. */
    var onCastSettled: (next: String?) -> Unit = {}
    private val waiting = ArrayList<String>()

    @Volatile internal var hosting = false
        private set
    private val castRefusals = AtomicInteger()

    /** The owner does not want to show the screen: everybody who waits for it is told so. */
    fun declineCast() { castRefusals.incrementAndGet() }

    /** Waits until casting begins. Null when it did, else what to tell the viewer; an empty text when the viewer left. */
    private fun waitForCast(inbox: LinkedBlockingQueue<JsonObject>): String? {
        val refusals = castRefusals.get()
        val end = System.nanoTime() + CAST_WAIT_MS * 1_000_000
        while (!hosting) {
            if (castRefusals.get() != refusals) return "对方没有同意投屏"
            if (System.nanoTime() > end) return "${config.deviceName} 还没有开始投屏，请在它上面点“开始投屏”后再连接"
            when (next(inbox, 100)?.str("t")) { CLOSED_TYPE, "stop" -> return "" }
        }
        return null
    }
    @Volatile private var server: ServerSocket? = null
    private val senders = ConcurrentHashMap<String, FileSender>()
    private val connections = AtomicInteger()

    val port: Int get() = server?.localPort ?: controlPort
    val discovering: Boolean get() = discovery.running

    /** Opens the control port. Does nothing when it is open already. */
    @Synchronized
    fun start() {
        if (server != null) return
        val s = ServerSocket()
        s.reuseAddress = false
        try {
            s.bind(InetSocketAddress(controlPort), 16)
        } catch (e: IOException) {
            Log.w(TAG, "control port $controlPort is taken, using a free one: ${e.message}")
            s.bind(InetSocketAddress(0), 16)
        }
        server = s
        Thread({ acceptLoop(s) }, "lumio-accept").apply { isDaemon = true; start() }
        publishDevices()
    }

    @Synchronized
    fun stop() {
        discovery.stop()
        hub?.endAll("对方关闭了流光")
        server?.close()
        server = null
    }

    fun startDiscovery() = discovery.start()
    fun stopDiscovery() = discovery.stop()
    fun refresh() {
        discovery.query()
        publishDevices()
    }

    /** The name or another announced property changed. */
    fun announce() = discovery.announceNow()

    fun setHosting(on: Boolean) {
        if (hosting == on) return
        hosting = on
        hub?.forgetViewer()
        if (!on) hub?.endAll("对方停止了投屏")
        updateHost()
        announce()
    }

    /** Sends every viewer away but goes on listening. */
    fun disconnectViewers() { hub?.endAll("对方断开了连接") }

    internal fun updateHost() {
        val before = _host.value.phase
        _host.value = hub?.status(hosting) ?: HostStatus()
        if (_host.value.phase != before) announce()
    }

    private fun announcement(): JsonObject = mapOf(
        "m" to "lumio", "v" to PROTOCOL_VERSION, "t" to "here", "id" to identity.deviceId, "fp" to identity.fingerprint,
        "name" to config.deviceName, "kind" to config.kind.wire, "port" to port, "host" to hosting, "mac" to config.mac,
        "os" to config.os, "busy" to (hub?.busy ?: false),
    )

    internal fun hello(purpose: String): JsonObject = mapOf(
        "t" to "hello", "v" to PROTOCOL_VERSION, "id" to identity.deviceId, "name" to config.deviceName, "kind" to config.kind.wire,
        "os" to config.os, "appVersion" to APP_VERSION, "purpose" to purpose,
    )

    internal fun macOf(fingerprint: String): String? = discovery.devices().firstOrNull { it.fingerprint == fingerprint }?.mac

    /** One after the other: two threads at once, as at the end of a session, and the older list could come last and stay. */
    fun publishDevices() {
        synchronized(publishing) {
            val online = discovery.devices().associateBy { it.fingerprint }
            val out = ArrayList<RemoteDevice>()
            for (k in trust.all()) {
                val a = online[k.fingerprint]
                if (a != null) trust.update(k.fingerprint) {
                    it.copy(name = a.name, kind = a.kind, os = a.os, address = a.address, port = a.port, mac = a.mac ?: it.mac, lastSeen = System.currentTimeMillis())
                }
                out += RemoteDevice(
                    k.id, k.fingerprint, k.alias ?: a?.name ?: k.name, a?.kind ?: k.kind, a?.os ?: k.os, a?.address ?: k.address, a?.port ?: k.port,
                    a != null, a?.host ?: false, true, a?.mac ?: k.mac, if (a != null) System.currentTimeMillis() else k.lastSeen, a?.busy ?: false,
                )
            }
            for (a in online.values) if (!trust.isTrusted(a.fingerprint)) out += RemoteDevice(
                a.id, a.fingerprint, a.name, a.kind, a.os, a.address, a.port, true, a.host, false, a.mac, System.currentTimeMillis(), a.busy,
            )
            _devices.value = out.sortedWith(compareBy({ !it.online }, { !it.trusted }, { it.name.lowercase() }, { it.fingerprint }))
        }
    }

    // ------------------------------------------------------------ outgoing

    /** [device] is a device of the list. */
    fun connect(device: RemoteDevice, request: StreamRequest, video: VideoSink, audio: AudioSink?, hooks: ViewerHooks): ViewerSession =
        ViewerSession(this, ViewerSession.Target(device.address, device.port, device.fingerprint, device.name, device.kind), request, video, audio, hooks).also { it.start() }

    /** [target] is `address` or `address:port`, or null is returned when it is not. */
    fun connect(target: String, request: StreamRequest, video: VideoSink, audio: AudioSink?, hooks: ViewerHooks): ViewerSession? {
        val (address, port) = parseTarget(target) ?: return null
        return ViewerSession(this, ViewerSession.Target(address, port, null, address, DeviceKind.PC), request, video, audio, hooks).also { it.start() }
    }

    /** We were the one that used [fingerprint]: it can be opened again at once. */
    internal fun onViewerLeaves(fingerprint: String) {
        discovery.free(fingerprint)
        publishDevices()
    }

    internal fun onViewerEnded(session: ViewerSession) {
        Log.i(TAG, "session with ${session.state.value.deviceName} ended")
        publishDevices()
    }

    /** Sends files one after another. Returns the keys under which [transfers] shows them. */
    fun sendFiles(device: RemoteDevice, files: List<OutgoingFile>): List<String> {
        val keys = files.map { sha256("out|${device.fingerprint}|${it.name}|${it.size}".toByteArray()).toHex().take(12) }
        files.forEachIndexed { i, f -> onProgress(FileProgress(keys[i], f.name, 0, f.size, incoming = false, finished = false, peer = device.name)) }
        Thread({ runSender(device, files, keys) }, "lumio-send").start()
        return keys
    }

    private fun runSender(device: RemoteDevice, files: List<OutgoingFile>, keys: List<String>) {
        var connection: ControlConnection? = null
        try {
            val socket = tls.connect(InetAddress.getByName(device.address), device.port)
            val c = ControlConnection(socket, "lumio-file")
            connection = c
            if (c.peerFingerprintHex != device.fingerprint) throw TransferException("对方的身份与之前保存的不一致")
            if (!trust.isTrusted(device.fingerprint)) throw TransferException("请先连接并配对这台设备")
            c.trusted = true
            val sender = FileSender(c, device.name, ::onProgress)
            keys.forEach { senders[it] = sender }
            c.start(object : ControlConnection.Listener {
                override fun onMessage(message: JsonObject) { sender.inbox.put(message) }
                override fun onClosed(reason: String) { sender.inbox.put(FileSender.CLOSED) }
            })
            c.send(hello("file"))
            val welcome = sender.inbox.poll(10, TimeUnit.SECONDS)
            if (welcome?.str("t") != "welcome") throw TransferException("对方没有回应")
            if (welcome.bool("trusted") != true) throw TransferException("对方还没有信任这台设备，请先配对")
            sender.send(files, keys)
        } catch (e: Exception) {
            val text = if (e is TransferException) e.message!! else "发送中断，再次发送会从中断处继续"
            Log.w(TAG, "sending to ${device.name}: ${e.message}")
            _transfers.update { list -> list.map { if (it.key in keys && !it.finished && it.error == null) it.copy(error = text) else it } }
        } finally {
            keys.forEach { senders.remove(it) }
            connection?.finish()
        }
    }

    fun cancelTransfer(key: String) { senders[key]?.cancel() }
    fun clearTransfers() = _transfers.update { list -> list.filter { !it.finished && it.error == null } }

    private fun onProgress(p: FileProgress) = _transfers.update { list ->
        val i = list.indexOfFirst { it.key == p.key && it.incoming == p.incoming }
        if (i < 0) (listOf(p) + list).take(100) else list.toMutableList().also { it[i] = p }
    }

    /** Sends the magic packet. False when the address of its network card is not known. */
    fun wake(device: RemoteDevice): Boolean {
        val mac = WakeOnLan.parse(device.mac) ?: return false
        Thread({ WakeOnLan.wake(mac) }, "lumio-wake").start()
        return true
    }

    /** Takes the trust back, and with it all that the device has open here: the picture, the control, files on their way. */
    fun forget(fingerprint: String) {
        trust.remove(fingerprint)
        hub?.revoke(fingerprint)
        for (c in served) if (c.peerFingerprintHex == fingerprint) { c.trusted = false; c.finish() }
        publishDevices()
    }

    fun rename(fingerprint: String, name: String) {
        trust.update(fingerprint) { it.copy(alias = name.trim().take(40).ifEmpty { null }) }
        publishDevices()
    }

    fun shareClipboard(text: String) { if (config.allowClipboard) hub?.broadcastClipboard(text) }
    fun shareClipboardImage(png: ByteArray) { if (config.allowClipboard) hub?.broadcastClipboardImage(png) }

    // ------------------------------------------------------------ incoming

    private fun acceptLoop(s: ServerSocket) {
        while (!s.isClosed) {
            val socket = try {
                s.accept()
            } catch (e: IOException) {
                if (s.isClosed) return
                Log.w(TAG, "accept", e)
                Thread.sleep(200)
                continue
            }
            if (connections.get() >= MAX_CONNECTIONS || gate.isBlocked(socket.inetAddress.hostAddress ?: "")) {
                socket.close()
                continue
            }
            connections.incrementAndGet()
            Thread({
                try {
                    serve(socket)
                } catch (e: IOException) {
                    Log.d(TAG, "${socket.inetAddress.hostAddress}: ${e.message}")
                } catch (e: Exception) {
                    Log.e(TAG, "connection handler failed", e)
                } finally {
                    connections.decrementAndGet()
                }
            }, "lumio-serve").apply { isDaemon = true; start() }
        }
    }

    private fun serve(plain: Socket) {
        val connection = try {
            ControlConnection(tls.accept(plain), "lumio-peer")
        } catch (e: IOException) {
            plain.close()
            throw e
        }
        val fp = connection.peerFingerprintHex
        val address = connection.address.hostAddress ?: ""
        val inbox = LinkedBlockingQueue<JsonObject>()
        var files: FileReceiver? = null
        val images = ConcurrentImage()
        // Known here before the trust is asked: whoever is forgotten in this moment is found in one place or the other.
        served += connection
        connection.trusted = trust.isTrusted(fp)
        connection.start(object : ControlConnection.Listener {
            override fun onMessage(message: JsonObject) {
                // Files are written on the reading thread: a slow disk then slows the sender down by itself.
                files?.onMessage(message) ?: inbox.put(message)
            }
            override fun onBinary(transferId: Long, offset: Long, data: ByteArray, at: Int, length: Int) {
                files?.onBinary(transferId, offset, data, at, length) ?: images.target?.onBinary(transferId, offset, data, at, length)
            }
            override fun onClosed(reason: String) {
                files?.abandon("连接断开，对方再次发送会从中断处继续")
                inbox.put(mapOf("t" to CLOSED_TYPE, "reason" to reason))
            }
        })
        try {
            val hello = next(inbox, 10_000) ?: return
            if (hello.str("t") != "hello" || hello.str("id") != Identity.deviceId(fp)) return
            val name = trust[fp]?.alias ?: Discovery.cleanName(hello.str("name"), hello.str("id")!!)
            val kind = DeviceKind.of(hello.str("kind"))
            val wantsFiles = hello.str("purpose") == "file"
            if (connection.trusted) {
                trust.update(fp) { it.copy(name = Discovery.cleanName(hello.str("name"), it.name), kind = kind, os = hello.str("os") ?: it.os, address = address, lastSeen = System.currentTimeMillis()) }
                if (wantsFiles) files = FileReceiver(connection, store, { config.allowFiles && connection.trusted }, name, ::onProgress)
            }
            connection.send(welcome(connection.trusted))
            while (true) {
                val m = next(inbox, if (connection.trusted) 120_000 else 90_000) ?: return
                when (m.str("t")) {
                    CLOSED_TYPE -> return
                    "pair" -> {
                        if (!pairAsHost(connection, inbox, m, hello, name, kind, address)) return
                        connection.send(welcome(true))
                        if (wantsFiles) files = FileReceiver(connection, store, { config.allowFiles && connection.trusted }, name, ::onProgress)
                    }
                    "start" -> if (connection.trusted) {
                        serveSession(connection, inbox, name, m, images)
                        return
                    }
                }
            }
        } finally {
            served -= connection
            connection.finish()
        }
    }

    /** Lets clipboard pictures reach the session that begins after the connection's listener was made. */
    private class ConcurrentImage { @Volatile var target: ImageAssembler? = null }

    private fun serveSession(c: ControlConnection, inbox: LinkedBlockingQueue<JsonObject>, name: String, start: JsonObject, images: ConcurrentImage) {
        val h = hub
        val s = source
        if (h == null || s == null) {
            c.send("failed", "code" to "unsupported", "message" to "这台设备不能投屏")
            return
        }
        if (hosting && h.resting && start.str("role") == ViewerRole.WATCH.wire) {
            c.send("failed", "code" to "idle", "message" to "对方现在没有在共享画面")
            return
        }
        if (hosting && !h.admits(c.peerFingerprintHex)) {
            // The screen is kept ready for another device that has just left. This one needs an answer of its own.
            s.stop()
            val end = System.nanoTime() + 3_000_000_000L
            while (hosting && System.nanoTime() < end) if (next(inbox, 50)?.str("t") in listOf(CLOSED_TYPE, "stop")) return
            if (hosting) {
                c.send("failed", "code" to "busy", "message" to "对方刚结束投屏，请稍后再试")
                return
            }
        }
        if (!hosting) {
            c.send("waiting", "message" to "请在“${config.deviceName}”上同意投屏")
            // List and callback under one lock: a device that leaves must not take back the question of a new one.
            synchronized(waiting) { waiting += name; onCastWanted(name) }
            val refusal = try { waitForCast(inbox) } finally { synchronized(waiting) { waiting.remove(name); onCastSettled(waiting.lastOrNull()) } }
            if (refusal != null) {
                if (refusal.isNotEmpty()) c.send("failed", "code" to "notHosting", "message" to refusal)
                return
            }
        }
        images.target = ImageAssembler { if (config.allowClipboard) s.setClipboardImage(it) }
        try {
            h.serve(c, inbox, name, start, CLOSED_TYPE) { id, size -> images.target?.begin(id, size) }
        } catch (e: HostRefused) {
            c.send("failed", "code" to e.code, "message" to e.message)
        }
    }

    private fun next(inbox: LinkedBlockingQueue<JsonObject>, timeoutMs: Long): JsonObject? = inbox.poll(timeoutMs, TimeUnit.MILLISECONDS)

    private fun welcome(trusted: Boolean): JsonObject {
        val base = source?.caps() ?: RemoteCaps(files = config.allowFiles)
        val caps = base.copy(watch = true, viewOnly = true, muteHost = true, lockOnEnd = base.power)
        return mapOf(
            "t" to "welcome", "v" to PROTOCOL_VERSION, "id" to identity.deviceId, "name" to config.deviceName, "kind" to config.kind.wire,
            "os" to config.os, "appVersion" to APP_VERSION, "trusted" to trusted,
            "displays" to if (trusted) source?.displays().orEmpty().map { it.toJson() } else emptyList(),
            "caps" to if (trusted) caps.toJson() else emptyMap<String, Any>(),
        )
    }

    private fun pairAsHost(
        c: ControlConnection, inbox: LinkedBlockingQueue<JsonObject>, first: JsonObject, hello: JsonObject, name: String, kind: DeviceKind, address: String,
    ): Boolean {
        fun refuse(reason: String): Boolean {
            c.send("pairResult", "ok" to false, "reason" to reason)
            return false
        }
        if (gate.isBlocked(address)) return refuse("请稍后再试")
        if (!gate.enter()) return refuse("对方正在处理另一个配对请求")
        val answer = LinkedBlockingQueue<Boolean>()
        try {
            val commit = Pairing.decode(first.str("commit"), 32) ?: return refuse("配对数据无效")
            val hostNonce = Pairing.randomNonce()
            c.send("pairNonce", "nonce" to Pairing.encode(hostNonce))
            var viewerNonce: ByteArray? = null
            while (viewerNonce == null) {
                val m = next(inbox, 15_000) ?: return false
                if (m.str("t") == CLOSED_TYPE) return false
                if (m.str("t") == "pairReveal") viewerNonce = Pairing.decode(m.str("nonce"), 32) ?: return false
            }
            if (!Pairing.same(Pairing.commitment(viewerNonce), commit)) {
                Log.w(TAG, "$address broke its pairing commitment")
                gate.refused(address)
                return false
            }
            val code = Pairing.code(c.peerFingerprint, identity.fingerprintBytes, viewerNonce, hostNonce)
            _pairing.value = PairingRequest(name, kind, address, code) { answer.offer(it) }
            val end = System.nanoTime() + 90_000_000_000L
            var allowed: Boolean? = null
            while (allowed == null) {
                allowed = answer.poll(200, TimeUnit.MILLISECONDS)
                if (System.nanoTime() > end) return refuse("对方没有在 90 秒内确认")
                val m = inbox.peek()
                if (allowed == null && m != null) {
                    if (m.str("t") == CLOSED_TYPE) return false
                    inbox.poll()
                }
            }
            if (!allowed) {
                gate.refused(address)
                return refuse("对方拒绝了配对")
            }
            gate.accepted(address)
            val fp = c.peerFingerprintHex
            trust.put(KnownDevice(fp, name, trust[fp]?.alias, kind, hello.str("os").orEmpty().take(40), address, CONTROL_PORT, macOf(fp), System.currentTimeMillis()))
            c.trusted = true
            c.send("pairResult", "ok" to true, "reason" to "")
            publishDevices()
            return true
        } finally {
            _pairing.value = null
            gate.leave()
        }
    }

    companion object {
        private const val TAG = "Node"
        private const val CLOSED_TYPE = " closed"
        private const val MAX_CONNECTIONS = 24

        fun parseTarget(text: String): Pair<String, Int>? {
            val t = text.trim().replace('：', ':').replace('。', '.')
            val parts = t.split(':')
            if (parts.size > 2) return null
            val port = if (parts.size == 2) parts[1].toIntOrNull()?.takeIf { it in 1..65535 } ?: return null else CONTROL_PORT
            val numbers = parts[0].split('.')
            if (numbers.size == 4 && numbers.all { n -> n.length in 1..3 && n.toIntOrNull()?.let { it in 0..255 } == true }) return parts[0] to port
            // Host names of the local network are fine too, bare numbers are not.
            if (Regex("[A-Za-z][A-Za-z0-9-]*(\\.[A-Za-z0-9-]+)*").matches(parts[0])) return parts[0] to port
            return null
        }
    }
}
