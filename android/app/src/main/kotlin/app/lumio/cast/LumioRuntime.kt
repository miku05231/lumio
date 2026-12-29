package app.lumio.cast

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
    private val terminalNotified = HashSet<String>()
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
    /** The one active outgoing session, if any. */
    var viewer by mutableStateOf<ViewerController?>(null)
        private set

    fun start() {
        if (started) return
        started = true
        try {
            val wifi = app.applicationContext.getSystemService(WifiManager::class.java)
            multicast = wifi?.createMulticastLock("lumio-discovery")?.apply {
                setReferenceCounted(false); acquire()
            }
        } catch (_: Exception) {}
        node.onCastWanted = { name -> pendingCastRequest.value = name }
        try { node.start() } catch (_: Exception) {}
        try { node.startDiscovery() } catch (_: Exception) {}
        scope.launch {
            node.transfers.collect { list -> publishTransferNotifications(list) }
        }
        scope.launch {
            settings.values.collect { try { node.announce() } catch (_: Exception) {} }
        }
        scope.launch {
            combine(settings.values.map { it.allowControl }, ShellControl.available) { allowed, helper -> allowed to helper }
                .distinctUntilChanged().drop(1).collect { node.refreshCaps() }
        }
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
        lastNotify.keys.retainAll(alive)
        for (t in list) {
            if (t.finished || t.error != null) {
                if (terminalNotified.add(t.key)) {
                    if (t.error != null) NotificationHelper.transferFailed(app, t) else NotificationHelper.transferFinished(app, t)
                }
            } else {
                val last = lastNotify[t.key] ?: 0L
                if (now - last >= 250) {
                    lastNotify[t.key] = now
                    NotificationHelper.transferProgress(app, t)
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
        if (!settings.values.value.allowFiles) { fileNotice.value = "已在设置中关闭文件接收；请先允许文件"; return false }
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
}
