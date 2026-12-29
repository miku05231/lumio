package app.lumio.cast.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import app.lumio.cast.AppSettings
import app.lumio.cast.ThemeChoice
import app.lumio.core.DeviceKind
import app.lumio.core.FileProgress
import app.lumio.core.HostPhase
import app.lumio.core.HostStatus
import app.lumio.core.RemoteDevice
import app.lumio.core.VideoCodec
import app.lumio.core.VideoFormat

/** Deterministic sample content for the JVM screenshot renderer. No network objects are created. */
internal object PreviewData {
    val local = RemoteDevice(
        id = "pixel-preview", fingerprint = "fp-local", name = "我的 Pixel 9", kind = DeviceKind.PHONE,
        os = "Android 15", address = "192.168.1.23", port = 47831, online = true,
        acceptsSessions = false, trusted = true, mac = "", lastSeen = 0,
    )

    val studio = RemoteDevice(
        id = "studio-preview", fingerprint = "fp-studio", name = "工作室电脑", kind = DeviceKind.PC,
        os = "Windows 11", address = "192.168.1.12", port = 47831, online = true,
        acceptsSessions = true, trusted = true, mac = "", lastSeen = 0,
    )

    val laptop = RemoteDevice(
        id = "laptop-preview", fingerprint = "fp-laptop", name = "书房笔记本", kind = DeviceKind.LAPTOP,
        os = "Windows 11", address = "192.168.1.18", port = 47831, online = true,
        acceptsSessions = true, trusted = true, mac = "", lastSeen = 0,
    )

    val tablet = RemoteDevice(
        id = "tablet-preview", fingerprint = "fp-tablet", name = "共享平板", kind = DeviceKind.TABLET,
        os = "Android 15", address = "192.168.1.31", port = 47831, online = true,
        acceptsSessions = true, trusted = true, mac = "", lastSeen = 0,
    )

    val guest = RemoteDevice(
        id = "phone-preview", fingerprint = "fp-phone", name = "小满的手机", kind = DeviceKind.PHONE,
        os = "Android 14", address = "192.168.1.42", port = 47831, online = false,
        acceptsSessions = true, trusted = false, mac = "", lastSeen = 0,
    )

    val devices: List<RemoteDevice> = listOf(local, studio, laptop, tablet, guest)

    val format = VideoFormat(VideoCodec.H264, 1920, 1080, 60, 12000)

    val idleHost = HostStatus(phase = HostPhase.LISTENING, viewers = emptyList(), rttMs = 4.0)

    val liveHost = HostStatus(
        phase = HostPhase.ACTIVE, viewers = listOf("工作室电脑", "书房笔记本"), format = format,
        fps = 59.4, sentMbps = 11.6, lossPercent = 0.3, rttMs = 9.4,
    )

    val transfers: List<FileProgress> = listOf(
        FileProgress(
            key = "in-1", name = "旅行照片.zip", done = 184L * 1024 * 1024, size = 512L * 1024 * 1024,
            incoming = true, finished = false, peer = "工作室电脑",
        ),
        FileProgress(
            key = "out-1", name = "设计稿.fig", done = 40L * 1024 * 1024, size = 120L * 1024 * 1024,
            incoming = false, finished = false, peer = "书房笔记本",
        ),
        FileProgress(
            key = "in-2", name = "行程单.pdf", done = 2_400_000, size = 2_400_000, incoming = true,
            finished = true, location = "下载/Lumio/行程单.pdf", peer = "书房笔记本",
        ),
        FileProgress(
            key = "out-2", name = "原图.jpg", done = 8_100_000, size = 8_100_000, incoming = false,
            finished = true, peer = "工作室电脑",
        ),
    )

    fun settings(dark: Boolean, reduceMotion: Boolean = false): AppSettings = AppSettings(
        deviceName = "我的 Pixel 9", theme = if (dark) ThemeChoice.DARK else ThemeChoice.LIGHT,
        reduceMotion = reduceMotion, allowControl = true,
    )
}

/** The four shipped pages inside the shipped bottom bar and edge-to-edge padding. */
@Composable
internal fun PreviewApp(tab: AppTab, dark: Boolean, reduceMotion: Boolean = false, settings: AppSettings = PreviewData.settings(dark, reduceMotion)) {
    LumioTheme(choice = if (dark) ThemeChoice.DARK else ThemeChoice.LIGHT, reduceMotion = reduceMotion) {
        val colors = LocalLumioColors.current
        Column(Modifier.fillMaxSize().background(colors.bg)) {
            Box(Modifier.weight(1f).fillMaxWidth().statusBarsPadding()) {
                when (tab) {
                    AppTab.DEVICES -> DevicesScreen(devices = PreviewData.devices, localDeviceId = PreviewData.local.id)
                    AppTab.CAST -> CastScreen(
                        host = if (dark) PreviewData.idleHost else PreviewData.liveHost,
                        casting = !dark, settings = settings, accessibilityEnabled = false,
                        deviceName = "我的 Pixel 9", onStart = {}, onStop = {}, onToggleControl = {},
                        onOpenAccessibility = {}, onOpenSettings = {},
                    )
                    AppTab.FILES -> FilesScreen(transfers = PreviewData.transfers, pendingFiles = emptyList(), devices = PreviewData.devices)
                    AppTab.SETTINGS -> SettingsScreen(settings = settings, accessibilityEnabled = false)
                }
            }
            LumioBottomBar(current = tab, onSelect = {})
        }
    }
}

/** Puts a sample picture on the lit screen of the first device, as a previous session would have left it. */
internal fun seedScreens() {
    val bytes = requireNotNull(PreviewData::class.java.getResourceAsStream("/screen-pc.jpg")).use { it.readBytes() }
    app.lumio.cast.ScreenStore.put(PreviewData.studio.fingerprint, android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size))
}
