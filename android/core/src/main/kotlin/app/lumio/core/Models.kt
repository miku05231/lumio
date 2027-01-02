package app.lumio.core

const val APP_VERSION = "1.4.1"
const val PROTOCOL_VERSION = 1
const val DISCOVERY_PORT = 47830
const val CONTROL_PORT = 47831
const val MEDIA_PORT = 47832
const val DEFAULT_MAX_DATAGRAM = 1400

enum class VideoCodec(val wire: String, val label: String, val bitsPerPixel: Double) {
    H264("h264", "H.264", 0.10),
    HEVC("hevc", "HEVC", 0.07),
    AV1("av1", "AV1", 0.055);

    companion object {
        fun of(wire: String?): VideoCodec? = entries.firstOrNull { it.wire == wire }
    }
}

enum class StreamMode(val wire: String) { MIRROR("mirror"), EXTEND("extend") }

enum class ViewerRole(val wire: String) { CONTROL("control"), WATCH("watch") }

enum class DeviceKind(val wire: String) {
    PC("pc"), LAPTOP("laptop"), PHONE("phone"), TABLET("tablet");

    val handheld get() = this == PHONE || this == TABLET

    companion object {
        fun of(wire: String?): DeviceKind = entries.firstOrNull { it.wire == wire } ?: PC
    }
}

data class DisplayInfo(
    val id: String, val name: String, val width: Int, val height: Int, val hz: Int,
    val primary: Boolean, val virtual: Boolean,
) {
    fun toJson(): JsonObject = mapOf(
        "id" to id, "name" to name, "width" to width, "height" to height, "hz" to hz,
        "primary" to primary, "virtual" to virtual,
    )

    companion object {
        fun listOf(items: List<Any?>): List<DisplayInfo> = items.mapNotNull { item ->
            @Suppress("UNCHECKED_CAST") val o = item as? JsonObject ?: return@mapNotNull null
            DisplayInfo(
                o.str("id") ?: return@mapNotNull null, o.str("name").orEmpty(), o.int("width") ?: 0, o.int("height") ?: 0,
                o.int("hz") ?: 60, o.bool("primary") ?: false, o.bool("virtual") ?: false,
            )
        }
    }
}

data class StreamRequest(
    val mode: StreamMode = StreamMode.MIRROR,
    val displayId: String? = null,
    val width: Int = 1920,
    val height: Int = 1080,
    val fps: Int = 60,
    val bitrateKbps: Int = 0,
    val codecs: List<VideoCodec> = listOf(VideoCodec.H264),
    val audio: Boolean = true,
    val maxDatagram: Int = DEFAULT_MAX_DATAGRAM,
    val role: ViewerRole = ViewerRole.CONTROL,
)

/** How long a request for this screen waits for its owner. */
internal const val CAST_WAIT_MS = 60_000L

/** What is really being sent. */
data class VideoFormat(val codec: VideoCodec, val width: Int, val height: Int, val fps: Int, val bitrateKbps: Int)

data class RemoteCaps(
    val input: Boolean = false, val touch: Boolean = false, val pad: Boolean = false, val clipboard: Boolean = false,
    val files: Boolean = false, val privacy: Boolean = false, val extend: Boolean = false, val power: Boolean = false,
    val audio: Boolean = false, val watch: Boolean = false, val viewOnly: Boolean = false,
    val muteHost: Boolean = false, val lockOnEnd: Boolean = false,
) {
    fun toJson(): JsonObject = mapOf(
        "input" to input, "touch" to touch, "pad" to pad, "clipboard" to clipboard, "files" to files,
        "privacy" to privacy, "extend" to extend, "power" to power, "audio" to audio,
        "watch" to watch, "viewOnly" to viewOnly, "muteHost" to muteHost, "lockOnEnd" to lockOnEnd,
    )

    companion object {
        fun of(o: JsonObject?): RemoteCaps {
            fun b(k: String) = o?.bool(k) ?: false
            return RemoteCaps(
                b("input"), b("touch"), b("pad"), b("clipboard"), b("files"), b("privacy"), b("extend"), b("power"), b("audio"),
                b("watch"), b("viewOnly"), b("muteHost"), b("lockOnEnd"),
            )
        }
    }
}

data class CursorShape(val visible: Boolean, val id: Int, val hotX: Int, val hotY: Int, val width: Int, val height: Int, val png: ByteArray?)

data class PadState(
    val buttons: Int = 0, val lt: Int = 0, val rt: Int = 0,
    val lx: Int = 0, val ly: Int = 0, val rx: Int = 0, val ry: Int = 0,
)

object PadButton {
    const val UP = 0x0001
    const val DOWN = 0x0002
    const val LEFT = 0x0004
    const val RIGHT = 0x0008
    const val START = 0x0010
    const val BACK = 0x0020
    const val L3 = 0x0040
    const val R3 = 0x0080
    const val LB = 0x0100
    const val RB = 0x0200
    const val GUIDE = 0x0400
    const val A = 0x1000
    const val B = 0x2000
    const val X = 0x4000
    const val Y = 0x8000
}

enum class TouchPhase { DOWN, MOVE, UP, CANCEL }

object SystemAction {
    const val BACK = 1
    const val HOME = 2
    const val RECENTS = 3
    const val NOTIFICATIONS = 4
    const val LOCK = 5
}

/** One device of the list, known, seen on the network, or both. */
data class RemoteDevice(
    val id: String, val fingerprint: String, val name: String, val kind: DeviceKind, val os: String,
    val address: String, val port: Int, val online: Boolean, val acceptsSessions: Boolean, val trusted: Boolean,
    val mac: String?, val lastSeen: Long, val busy: Boolean = false,
)

data class PairingRequest(
    val deviceName: String, val kind: DeviceKind, val address: String, val code: String, val answer: (Boolean) -> Unit,
)

enum class SessionPhase { CONNECTING, PAIRING, STARTING, STREAMING, RECONNECTING, ENDED }

data class SessionStats(
    val fps: Double = 0.0, val mbps: Double = 0.0, val rttMs: Double = 0.0, val hostMs: Double = 0.0,
    val networkMs: Double = 0.0, val decodeMs: Double = 0.0, val renderMs: Double = 0.0, val lossPercent: Double = 0.0,
    val recovered: Long = 0, val format: VideoFormat? = null, val decoderName: String = "",
) {
    val totalMs get() = hostMs + networkMs + decodeMs + renderMs
}

data class FileProgress(
    val key: String, val name: String, val done: Long, val size: Long, val incoming: Boolean,
    val finished: Boolean, val error: String? = null, val location: String? = null, val peer: String = "",
)

fun automaticBitrateKbps(codec: VideoCodec, width: Int, height: Int, fps: Int): Int {
    val counted = if (fps > 60) 60 + (fps - 60) * 0.6 else fps.toDouble()
    return (width.toDouble() * height * counted * codec.bitsPerPixel / 1000).toInt().coerceIn(5_000, 120_000)
}
