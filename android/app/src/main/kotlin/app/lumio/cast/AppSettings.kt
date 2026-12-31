package app.lumio.cast

import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.TouchMode
import app.lumio.core.Json
import app.lumio.core.JsonObject
import app.lumio.core.Log
import app.lumio.core.VideoCodec
import app.lumio.core.bool
import app.lumio.core.double
import app.lumio.core.int
import app.lumio.core.obj
import app.lumio.core.str
import app.lumio.core.writeAtomically
import java.io.File
import java.io.IOException
import java.util.concurrent.Executors
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

enum class ThemeChoice(val wire: String, val label: String) { SYSTEM("system", "跟随系统"), LIGHT("light", "浅色"), DARK("dark", "深色") }

data class AppSettings(
    val deviceName: String = "",
    val theme: ThemeChoice = ThemeChoice.SYSTEM,
    val reduceMotion: Boolean = false,
    val haptics: Boolean = true,
    // Watching and controlling others
    val fps: Int = 60,
    val bitrateKbps: Int = 0,
    /** Longest side asked for; 0 follows this screen, -1 keeps the size of the other one. */
    val resolution: Int = -1,
    val codec: VideoCodec? = null,
    val fill: Boolean = false,
    val smooth: Boolean = false,
    val showStats: Boolean = false,
    val playAudio: Boolean = true,
    val pointerSpeed: Float = 1f,
    val naturalScroll: Boolean = true,
    val pictureInPicture: Boolean = true,
    val wakeOnConnect: Boolean = true,
    // This phone as the source
    val castAudio: Boolean = true,
    /** Upper limits for a viewer, 0 for none. Stored under new names: under the old ones they never had an effect. */
    val castFps: Int = 0,
    /** Longest side of the picture that is sent; 0 is the size of the screen. */
    val castSize: Int = 0,
    val allowControl: Boolean = false,
    val allowClipboard: Boolean = true,
    val allowFiles: Boolean = true,
    val castHintSeen: Boolean = false,
) {
    fun toJson(): JsonObject = mapOf(
        "deviceName" to deviceName, "theme" to theme.wire, "reduceMotion" to reduceMotion, "haptics" to haptics, "fps" to fps,
        "bitrateKbps" to bitrateKbps, "resolution" to resolution, "codec" to (codec?.wire ?: "auto"), "fill" to fill, "smooth" to smooth,
        "showStats" to showStats, "playAudio" to playAudio, "pointerSpeed" to pointerSpeed, "naturalScroll" to naturalScroll,
        "pictureInPicture" to pictureInPicture, "wakeOnConnect" to wakeOnConnect, "castAudio" to castAudio, "castMaxFps" to castFps,
        "castMaxSize" to castSize, "allowControl" to allowControl, "allowClipboard" to allowClipboard, "allowFiles" to allowFiles, "castHintSeen" to castHintSeen,
    )

    companion object {
        fun of(o: JsonObject): AppSettings {
            val d = AppSettings()
            fun b(k: String, v: Boolean) = o.bool(k) ?: v
            return AppSettings(
                deviceName = o.str("deviceName") ?: d.deviceName,
                theme = ThemeChoice.entries.firstOrNull { it.wire == o.str("theme") } ?: d.theme,
                reduceMotion = b("reduceMotion", d.reduceMotion), haptics = b("haptics", d.haptics),
                fps = o.int("fps")?.coerceIn(10, 240) ?: d.fps, bitrateKbps = o.int("bitrateKbps")?.coerceIn(0, 200_000) ?: d.bitrateKbps,
                resolution = o.int("resolution") ?: d.resolution, codec = VideoCodec.of(o.str("codec")), fill = b("fill", d.fill), smooth = b("smooth", d.smooth),
                showStats = b("showStats", d.showStats), playAudio = b("playAudio", d.playAudio),
                pointerSpeed = o.double("pointerSpeed")?.toFloat()?.coerceIn(0.3f, 3f) ?: d.pointerSpeed, naturalScroll = b("naturalScroll", d.naturalScroll),
                pictureInPicture = b("pictureInPicture", d.pictureInPicture), wakeOnConnect = b("wakeOnConnect", d.wakeOnConnect),
                castAudio = b("castAudio", d.castAudio), castFps = o.int("castMaxFps")?.let { if (it <= 0) 0 else it.coerceIn(10, 240) } ?: d.castFps,
                castSize = o.int("castMaxSize")?.let { if (it <= 0) 0 else it.coerceIn(360, 4096) } ?: d.castSize,
                allowControl = b("allowControl", d.allowControl), allowClipboard = b("allowClipboard", d.allowClipboard), allowFiles = b("allowFiles", d.allowFiles),
                castHintSeen = b("castHintSeen", d.castHintSeen),
            )
        }
    }
}

/** What the app remembers about one computer. */
data class DevicePrefs(val mode: TouchMode = TouchMode.TRACKPAD, val pad: OverlayLayout? = null, val keys: OverlayLayout? = null, val showKeys: Boolean = false) {
    fun toJson(): JsonObject = mapOf("mode" to mode.name, "pad" to pad?.toJson(), "keys" to keys?.toJson(), "showKeys" to showKeys)

    companion object {
        fun of(o: JsonObject) = DevicePrefs(
            TouchMode.entries.firstOrNull { it.name == o.str("mode") } ?: TouchMode.TRACKPAD,
            o.obj("pad")?.let(OverlayLayout::of), o.obj("keys")?.let(OverlayLayout::of), o.bool("showKeys") ?: false,
        )
    }
}

/** Settings in one JSON file, written in the background. */
class SettingsStore(private val file: File) {
    private val writer = Executors.newSingleThreadExecutor { Thread(it, "lumio-settings").apply { isDaemon = true } }
    private val devices = HashMap<String, DevicePrefs>()
    private val _values = MutableStateFlow(AppSettings())
    val values: StateFlow<AppSettings> = _values.asStateFlow()

    init {
        if (file.exists()) try {
            val o = Json.parseObject(file.readText())
            _values.value = AppSettings.of(o.obj("settings").orEmpty())
            o.obj("devices")?.forEach { (fp, v) ->
                @Suppress("UNCHECKED_CAST") (v as? JsonObject)?.let { devices[fp] = DevicePrefs.of(it) }
            }
        } catch (e: Exception) {
            Log.e("Settings", "unreadable, the defaults are used", e)
        }
    }

    fun update(change: (AppSettings) -> AppSettings) {
        synchronized(this) { _values.value = change(_values.value) }
        save()
    }

    @Synchronized
    fun device(fingerprint: String): DevicePrefs = devices[fingerprint] ?: DevicePrefs()

    fun updateDevice(fingerprint: String, change: (DevicePrefs) -> DevicePrefs) {
        if (fingerprint.isEmpty()) return
        synchronized(this) { devices[fingerprint] = change(device(fingerprint)) }
        save()
    }

    private fun save() {
        writer.execute {
            try {
                // Read here and not by the caller: of two changes at the same moment the newer state must be the last one written.
                val text = synchronized(this) {
                    Json.write(mapOf("settings" to _values.value.toJson(), "devices" to devices.mapValues { it.value.toJson() }))
                }
                writeAtomically(file, text.toByteArray())
            } catch (e: IOException) {
                Log.e("Settings", "not saved", e)
            }
        }
    }
}
