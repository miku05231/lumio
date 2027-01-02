package app.lumio.cast

import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.delay
import kotlinx.coroutines.Job
import app.lumio.core.WakeOnLan
import android.widget.Toast
import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import app.lumio.cast.files.MediaFileStore
import app.lumio.cast.files.SharedFiles
import app.lumio.cast.files.UriOutgoingFile
import app.lumio.cast.media.CodecSupport
import app.lumio.cast.service.CastLimits
import app.lumio.cast.service.LumioAccessibilityService
import app.lumio.cast.service.NotificationHelper
import app.lumio.cast.service.ScreenCastSource
import app.lumio.core.DeviceKind
import app.lumio.core.FileStore
import app.lumio.core.HostSource
import app.lumio.core.LumioNode
import app.lumio.core.NodeConfig
import app.lumio.core.RemoteDevice
import app.lumio.core.StreamRequest
import app.lumio.core.StreamMode
import app.lumio.core.VideoCodec
import app.lumio.core.ViewerRole
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import app.lumio.cast.shell.ShellControl
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

/** Live values the node asks for; edits in settings are visible to the next announcement or session. */
private class RuntimeConfig(private val store: SettingsStore) : NodeConfig {
    override val deviceName: String get() = store.values.value.deviceName.ifBlank { "Android 手机" }
    override val kind: DeviceKind = DeviceKind.PHONE
    override val os: String = "Android ${Build.VERSION.RELEASE}"
    override val mac: String? = null
    override val allowClipboard: Boolean get() = store.values.value.allowClipboard
    override val allowFiles: Boolean get() = store.values.value.allowFiles
}

/** Process-wide services: the Lumio node, capture source, file notifications and one active viewer. */
class LumioRuntime(private val app: Context, val settings: SettingsStore) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val folder = File(app.filesDir, "lumio").apply { mkdirs() }
    val source: ScreenCastSource = ScreenCastSource(app, { settings.values.value.allowControl }) {
        settings.values.value.let { CastLimits(it.castAudio, it.castFps, it.castSize) }
    }
    val node: LumioNode = LumioNode(folder, RuntimeConfig(settings), source, MediaFileStore(app))
    private var multicast: WifiManager.MulticastLock? = null
    private val lastNotify = HashMap<String, Long>()
    private val lastDone = HashMap<String, Long>()
    private val terminalNotified = HashSet<String>()
    private val shownTransfers = HashSet<String>()
    @Volatile private var started = false

    /** A trusted device asked to watch; the UI asks once for fresh capture consent. */
    val pendingCastRequest = MutableStateFlow<String?>(null)
    /** Files chosen or shared, waiting for a trusted target device. */
    val pendingSendFiles = MutableStateFlow<List<UriOutgoingFile>>(emptyList())
    /** Transient problem for the files page. */
    val fileNotice = MutableStateFlow<String?>(null)
    /** A tab requested from outside the composition (share sheet, file picker). */
    val requestedTab = MutableStateFlow<String?>(null)
    /** True while the active session is shown in a system picture-in-picture window. */
    var inPip by mutableStateOf(false)
    /** True while the person can see the app. */
    @Volatile var inFront = false
    /** Fingerprint of the sleeping device that is being woken for a session. */
    val waking = MutableStateFlow<String?>(null)
    private var wakeJob: Job? = null
    val updater = Updater(app, scope)
    /** The one active outgoing session, if any. */
    var viewer by mutableStateOf<ViewerController?>(null)
        private set

    fun start() {
        if (started) return
        started = true
        // The first look at the codecs of a phone takes a while. Done here it does not hold up the first session.
        Thread({ runCatching { CodecSupport.decodable } }, "lumio-codecs").start()
        try {
            val wifi = app.applicationContext.getSystemService(WifiManager::class.java)
            multicast = wifi?.createMulticastLock("lumio-discovery")?.apply {
                setReferenceCounted(false); acquire()
            }
        } catch (_: Exception) {}
        node.onCastWanted = { name ->
            pendingCastRequest.value = name
            // The small picture-in-picture window takes no touches.
            if (!inFront || inPip) NotificationHelper.castRequest(app, name)
        }
        node.onCastSettled = { next ->
            if (next == null) { pendingCastRequest.value = null; NotificationHelper.cancelCastRequest(app) }
            else if (pendingCastRequest.value != null) pendingCastRequest.value = next
        }
        try { node.start() } catch (_: Exception) {}
        try { node.startDiscovery() } catch (_: Exception) {}
        scope.launch {
            node.transfers.collect { list -> publishTransferNotifications(list) }
        }
        scope.launch {
            node.pairing.collect { tellAboutPairing() }
        }
        scope.launch {
            settings.values.collect { try { node.announce() } catch (_: Exception) {} }
        }
        scope.launch {
            combine(settings.values.map { it.allowControl }, ShellControl.available) { allowed, helper -> allowed to helper }
                .distinctUntilChanged().drop(1).collect { node.refreshCaps() }
        }
    }

    /** The question is in the app; while nobody can see or touch it there, a notification leads to it. Call on the main thread when that changes. */
    fun tellAboutPairing() {
        val request = node.pairing.value
        if (request != null && (!inFront || inPip)) NotificationHelper.pairing(app, request.deviceName) else NotificationHelper.cancelPairing(app)
    }

    fun stop() {
        if (!started) return
        started = false
        try { viewer?.dispose() } catch (_: Exception) {}
        viewer = null
        try { node.stop() } catch (_: Exception) {}
        multicast?.let { try { if (it.isHeld) it.release() } catch (_: Exception) {} }
        multicast = null
        scope.cancel()
    }

    private fun publishTransferNotifications(list: List<app.lumio.core.FileProgress>) {
        val now = System.currentTimeMillis()
        val alive = list.map { it.key }.toSet()
        terminalNotified.retainAll(alive)
        (shownTransfers - alive).forEach { NotificationHelper.cancelTransfer(app, it) }
        shownTransfers.retainAll(alive)
        lastNotify.keys.retainAll(alive)
        lastDone.keys.retainAll(alive)
        for (t in list) {
            if (t.finished || t.error != null) {
                if (terminalNotified.add(t.key)) {
                    shownTransfers += t.key
                    lastDone.remove(t.key)
                    NotificationHelper.showTransfer(app, t)
                }
            } else {
                // The same file may be sent once more.
                terminalNotified.remove(t.key)
                val last = lastNotify[t.key] ?: 0L
                // A file that still waits for its turn, or stands still, has nothing new to say.
                if (t.done > 0 && t.done != lastDone[t.key] && now - last >= 500) {
                    shownTransfers += t.key
                    lastNotify[t.key] = now
                    lastDone[t.key] = t.done
                    NotificationHelper.showTransfer(app, t)
                }
            }
        }
    }

    /** Called by the activity with a share intent payload. */
    fun offerSharedFiles(files: List<UriOutgoingFile>) {
        if (files.isNotEmpty()) {
            pendingSendFiles.value = files
            requestedTab.value = "files"
        }
    }

    /** Called by the document picker. */
    fun offerSendUris(uris: List<android.net.Uri>) {
        val files = uris.mapNotNull { SharedFiles.fromUri(app, it) }
        if (files.isEmpty()) { fileNotice.value = "无法读取所选文件，请换一个文件来源"; return }
        files.forEach { SharedFiles.persist(app, it.uri) }
        pendingSendFiles.value = files
        requestedTab.value = "files"
    }

    fun sendQueued(device: RemoteDevice): Boolean {
        val files = pendingSendFiles.value
        if (files.isEmpty()) return false
        if (!device.trusted) { fileNotice.value = "先连接 ${device.name} 完成配对，才能给它发送文件"; return false }
        if (!device.online) { fileNotice.value = "${device.name} 现在不在线"; return false }
        pendingSendFiles.value = emptyList()
        return try {
            node.sendFiles(device, files)
            true
        } catch (e: Exception) {
            fileNotice.value = e.message ?: "无法开始发送"
            false
        }
    }

    fun cancelQueued() { pendingSendFiles.value = emptyList() }

    private fun displayForRequest(): Triple<Int, Int, Float> {
        val metrics = app.resources.displayMetrics
        var w = metrics.widthPixels
        var h = metrics.heightPixels
        var refresh = 60f
        try {
            val display = app.getSystemService(android.hardware.display.DisplayManager::class.java)
                ?.getDisplay(android.view.Display.DEFAULT_DISPLAY)
            if (display != null) {
                val real = android.graphics.Point()
                @Suppress("DEPRECATION")
                display.getRealSize(real)
                // Application resources can describe only the current multi-window bounds.
                // "Follow this screen" means the whole panel, not the app's window.
                if (real.x > 0 && real.y > 0) { w = real.x; h = real.y }
                refresh = display.refreshRate
            }
        } catch (_: Exception) {}
        w = w.coerceAtLeast(320)
        h = h.coerceAtLeast(320)
        return Triple(w, h, refresh)
    }

    fun requestFor(device: RemoteDevice): StreamRequest {
        val s = settings.values.value
        val (w, h, hz) = displayForRequest()
        val (rw, rh) = DisplayPolicy.requestSize(w, h, s.resolution)
        val codecs = ArrayList<VideoCodec>()
        s.codec?.let { if (it in CodecSupport.decodable) codecs += it }
        CodecSupport.decodable.filter { it !in codecs }.forEach { codecs += it }
        return StreamRequest(
            mode = StreamMode.MIRROR, displayId = null, width = rw, height = rh,
            fps = DisplayPolicy.frameRate(hz, s.fps), bitrateKbps = s.bitrateKbps,
            codecs = codecs, audio = s.playAudio,
        )
    }

    fun canWake(device: RemoteDevice): Boolean =
        settings.values.value.wakeOnConnect && device.trusted && !device.online && WakeOnLan.parse(device.mac) != null

    /** Wakes a device that is asleep and connects as soon as it shows itself on the network. */
    fun wakeAndConnect(device: RemoteDevice) {
        if (viewer != null || waking.value == device.fingerprint || !canWake(device)) return
        wakeJob?.cancel()
        waking.value = device.fingerprint
        wakeJob = scope.launch {
            val awake = withTimeoutOrNull(WAKE_WAIT_MS) {
                val calls = launch { while (true) { node.wake(device); delay(8_000) } }
                val found = node.devices.map { list -> list.firstOrNull { it.fingerprint == device.fingerprint && it.online && it.acceptsSessions } }.filterNotNull().first()
                calls.cancel()
                found
            }
            waking.value = null
            if (awake == null) Toast.makeText(app, "没有叫醒 ${device.name}，请确认它开启了网络唤醒", Toast.LENGTH_LONG).show()
            else if (inFront) connect(awake)
        }
    }

    /** Takes a device out of the list: the trust, its last picture, and the call that may still be waking it. */
    fun forget(device: RemoteDevice) {
        if (waking.value == device.fingerprint) { wakeJob?.cancel(); waking.value = null }
        ScreenStore.forget(device.fingerprint)
        scope.launch(Dispatchers.IO) { node.forget(device.fingerprint) }
    }

    /** Opens one viewer session. If a previous session has ended it is released first. */
    fun connect(device: RemoteDevice, role: ViewerRole = ViewerRole.CONTROL) {
        if (viewer != null) return
        if (role == ViewerRole.WATCH && !device.trusted) {
            fileNotice.value = "配对后才能观看 ${device.name} 的画面"
            return
        }
        try {
            val request = requestFor(device).copy(role = role)
            val controller = ViewerController(app, node, settings, device, request) { msg ->
                fileNotice.value = msg
                NotificationHelper.alert(app, device.name, msg)
            }
            viewer = controller
        } catch (e: Exception) {
            fileNotice.value = e.message ?: "无法连接 ${device.name}"
        }
    }

    fun endViewer() {
        val v = viewer ?: return
        viewer = null
        try { settings.updateDevice(v.device.fingerprint) { prefs -> prefs.copy(pad = v.padLayout, keys = v.keyLayout, showKeys = v.keysVisible) } } catch (_: Exception) {}
        v.dispose()
    }

    fun accessibilityEnabled(): Boolean = LumioAccessibilityService.isEnabled(app)

    private companion object { const val WAKE_WAIT_MS = 90_000L }
}
