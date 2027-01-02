package app.lumio.cast.ui

import android.view.Surface
import android.view.MotionEvent
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.drawscope.Stroke
import app.lumio.cast.AppSettings
import app.lumio.cast.SessionUi
import app.lumio.cast.ThemeChoice
import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.OverlayControl
import app.lumio.cast.session.TouchEngine
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.TouchOutput
import app.lumio.cast.session.Viewport
import app.lumio.core.PadState
import app.lumio.core.RemoteCaps
import app.lumio.core.RemoteDevice
import app.lumio.core.SessionPhase
import app.lumio.core.SessionStats
import app.lumio.core.TouchPhase
import app.lumio.core.VideoCodec
import app.lumio.core.VideoFormat
import app.lumio.core.ViewerState
import kotlinx.coroutines.flow.MutableStateFlow

/**
 * Offline presentation state for Robolectric/Roborazzi. It implements the same [SessionUi]
 * contract as ViewerController so SessionScreen, its dock, editors and overlays are the real ones.
 */
internal class PreviewSessionUi(
    override val device: RemoteDevice = PreviewData.studio,
    dark: Boolean = false,
    initialState: ViewerState = streaming(device, dark),
    private val size: Pair<Float, Float> = 822f to 1782f,
) : SessionUi {
    override val preferences: AppSettings = AppSettings(deviceName = "我的 Pixel 9", theme = if (dark) ThemeChoice.DARK else ThemeChoice.LIGHT, allowControl = true)
    override val stateFlow = MutableStateFlow(initialState)
    override var pictureShown: Boolean by mutableStateOf(initialState.hasPicture)
    /** What fingers on the picture would have sent to the other device. */
    val sent = ArrayList<String>()
    override val engine: TouchEngine = TouchEngine(2f, object : TouchOutput {
        override fun touch(slot: Int, phase: TouchPhase, x: Float, y: Float, pressure: Float) { sent += "touch $phase" }
        override fun pointerTo(x: Float, y: Float) { sent += "to" }
        override fun pointerBy(dx: Float, dy: Float) { sent += "by" }
        override fun button(button: Int, down: Boolean) { sent += "button $button $down" }
        override fun wheel(vertical: Int, horizontal: Int) = Unit
        override fun transform(factor: Float, focusX: Float, focusY: Float, dx: Float, dy: Float) {
            viewport = viewport.transformed(factor, focusX, focusY, dx, dy)
        }
        override fun toggleKeyboard() = Unit
        override fun tick() = Unit
    })
    override var viewport: Viewport by mutableStateOf(Viewport(viewWidth = size.first, viewHeight = size.second, videoWidth = 1920, videoHeight = 1080))
    override val touchMode: TouchMode = TouchMode.TRACKPAD
    override var zoomOnly: Boolean by mutableStateOf(false)
    override var padLayout: OverlayLayout by mutableStateOf(OverlayLayout.gamepad)
    override var keyLayout: OverlayLayout by mutableStateOf(OverlayLayout.keys)
    override var padVisible: Boolean by mutableStateOf(false)
    override var keysVisible: Boolean by mutableStateOf(false)
    override var padEditing: Boolean by mutableStateOf(false)
    override var keysEditing: Boolean by mutableStateOf(false)
    override var editingPadId: Int? by mutableStateOf(null)
    override var editingKeyId: Int? by mutableStateOf(null)
    override var keyboardOpen: Boolean by mutableStateOf(false)
    override var sheetOpen: Boolean by mutableStateOf(false)
    override var qualityOpen: Boolean by mutableStateOf(false)
    override var layoutPanelOpen: Boolean by mutableStateOf(false)
    override var mouseCaptured: Boolean by mutableStateOf(false)
    override var notice: String? by mutableStateOf(null)
    override val cursorVisible: Boolean = false
    override val cursorBitmap: ImageBitmap? = null
    override val cursorHotX: Int = 0
    override val cursorHotY: Int = 0
    override val pointerHidden: Boolean = false
    override val pointerU: Float = 0.5f
    /** What the controls have sent last. */
    var pad: PadState = PadState()
    override val pointerV: Float = 0.5f
    override var showStats: Boolean by mutableStateOf(false)
    override val smooth: Boolean = dark
    override val audioOn: Boolean = true
    override var bitrateNow: Int = 0
    override var fpsNow: Int = 60
    override var runningMacroId: Int? = null
        private set
    override fun setSurface(surface: Surface?) = Unit
    override fun engineMs(): Long = System.nanoTime() / 1_000_000
    override fun changeTouchMode(mode: TouchMode) = Unit
    override fun changeZoomOnly(on: Boolean) { zoomOnly = on }
    override fun changeKeysVisible(on: Boolean) { keysVisible = on }
    override fun changeSmooth(on: Boolean) = Unit
    override fun setAudio(on: Boolean) = Unit
    override fun changeViewOnly(on: Boolean) { stateFlow.value = stateFlow.value.copy(viewOnly = on) }
    override fun changeMuteHost(on: Boolean) {
        if (stateFlow.value.controlling) stateFlow.value = stateFlow.value.copy(muteHost = on)
    }
    override fun changeLockOnEnd(on: Boolean) {
        val current = stateFlow.value
        if (current.controlling && current.caps.lockOnEnd) stateFlow.value = current.copy(lockOnEnd = on)
    }
    override fun setBitrate(kbps: Int) { bitrateNow = kbps }
    override fun setFps(fps: Int) { fpsNow = fps }
    override fun setStats(on: Boolean) { showStats = on }
    override fun toggleFill() { viewport = viewport.copy(fill = !viewport.fill, zoom = 1f, panX = 0f, panY = 0f).bounded() }
    override fun resetZoom() { viewport = viewport.copy(zoom = 1f, panX = 0f, panY = 0f).bounded() }
    override fun resetPad() { padLayout = OverlayLayout.gamepad }
    override fun resetKeys() { keyLayout = OverlayLayout.keys }
    override fun savePad(layout: OverlayLayout) { padLayout = layout }
    override fun saveKeys(layout: OverlayLayout) { keyLayout = layout }
    override fun toggleMouseCapture() { mouseCaptured = !mouseCaptured }
    override fun capturedPointerEvent(event: MotionEvent): Boolean = false
    override fun releaseMouseCapture() { mouseCaptured = false }
    override fun releasePhysicalPad() = Unit
    override fun sendKey(vk: Int) = Unit
    override fun sendChord(keys: List<Int>) = Unit
    override fun toggleMacro(control: OverlayControl) {
        runningMacroId = if (runningMacroId == control.id) null else control.id
    }
    override fun sendText(text: String) = Unit
    override fun sendPad(state: PadState) { pad = state }
    override fun statsLine(s: SessionStats): String = "${s.fps.toInt()} fps · ${"%.1f".format(s.mbps)} Mbps · ${s.totalMs} ms"

    companion object {
        fun streaming(device: RemoteDevice, dark: Boolean): ViewerState {
            val caps = RemoteCaps(
                input = true, touch = true, pad = true, clipboard = true, files = true,
                privacy = true, extend = true, power = true, audio = true,
                watch = true, viewOnly = true, muteHost = true, lockOnEnd = true,
            )
            return ViewerState(
                phase = SessionPhase.STREAMING, deviceName = device.name, kind = device.kind, fingerprint = device.fingerprint,
                caps = caps, format = VideoFormat(VideoCodec.H264, 1920, 1080, 60, 12_000), hasPicture = true,
                audio = true, stats = SessionStats(fps = 59.6, mbps = 11.4, rttMs = 8.2, hostMs = 4.1, networkMs = 1.8, decodeMs = 2.4, renderMs = 1.6, format = VideoFormat(VideoCodec.H264, 1920, 1080, 60, 12_000), decoderName = "c2.qti.avc.decoder.low_latency"),
            )
        }
    }
}

/** A calm illustrated desktop used only as the decoded-surface stand-in in JVM screenshots. */
@Composable
internal fun PreviewStage(modifier: Modifier = Modifier) {
    Canvas(modifier.fillMaxSize()) {
        val w = size.width
        val h = size.height
        drawRect(Color(0xFF172322))
        // desktop menu strip
        drawRect(Color(0xFF0F1B1A), Offset(0f, 0f), Size(w, h * 0.055f))
        drawCircle(Color(0xFF39C5BB), radius = w * 0.006f, center = Offset(w * 0.03f, h * 0.027f))
        drawRoundRect(Color(0xFF55706D), Offset(w * 0.05f, h * 0.022f), Size(w * 0.09f, h * 0.012f), CornerRadius(w * 0.006f))
        drawRoundRect(Color(0xFF55706D), Offset(w * 0.16f, h * 0.022f), Size(w * 0.06f, h * 0.012f), CornerRadius(w * 0.006f))
        drawCircle(Color(0xFF9DB1AF), radius = w * 0.007f, center = Offset(w * 0.955f, h * 0.027f))

        // left document window
        val doc = Offset(w * 0.055f, h * 0.11f)
        val docSize = Size(w * 0.55f, h * 0.79f)
        drawRoundRect(Color(0xFF101C1B), doc + Offset(0f, h * 0.012f), docSize, CornerRadius(w * 0.018f))
        drawRoundRect(Color(0xFFEDE9DC), doc, docSize, CornerRadius(w * 0.018f))
        drawRoundRect(Color(0xFF0B8F87), doc + Offset(w * 0.04f, h * 0.055f), Size(w * 0.20f, h * 0.035f), CornerRadius(w * 0.007f))
        drawRoundRect(Color(0xFF10201F), doc + Offset(w * 0.04f, h * 0.13f), Size(w * 0.34f, h * 0.028f), CornerRadius(w * 0.006f))
        val lineColor = Color(0xFF82928D)
        listOf(0.73f, 0.62f, 0.68f, 0.44f).forEachIndexed { i, fraction ->
            drawRoundRect(lineColor.copy(alpha = if (i == 0) 0.9f else 0.55f), doc + Offset(w * 0.04f, h * (0.205f + i * 0.036f)), Size(w * 0.47f * fraction, h * 0.012f), CornerRadius(w * 0.006f))
        }
        // a small editorial image block in the document
        val img = doc + Offset(w * 0.04f, h * 0.375f)
        drawRoundRect(Color(0xFFD5D5C4), img, Size(w * 0.27f, h * 0.28f), CornerRadius(w * 0.012f))
        drawCircle(Color(0xFFF3D8A6), radius = w * 0.035f, center = img + Offset(w * 0.19f, h * 0.08f))
        drawRoundRect(Color(0xFF3F7A72), img + Offset(0f, h * 0.17f), Size(w * 0.27f, h * 0.11f), CornerRadius(w * 0.012f))
        drawRoundRect(Color(0xFF2B5B55), img + Offset(w * 0.04f, h * 0.205f), Size(w * 0.16f, h * 0.075f), CornerRadius(w * 0.008f))
        listOf(0.38f, 0.20f, 0.34f).forEachIndexed { i, fraction ->
            drawRoundRect(lineColor.copy(alpha = 0.5f), img + Offset(w * 0.31f, h * (0.03f + i * 0.06f)), Size(w * 0.16f * fraction * 1.8f, h * 0.013f), CornerRadius(w * 0.006f))
        }
        drawRoundRect(Color(0xFF10201F).copy(alpha = 0.85f), doc + Offset(w * 0.04f, h * 0.70f), Size(w * 0.25f, h * 0.02f), CornerRadius(w * 0.006f))
        drawRoundRect(lineColor.copy(alpha = 0.55f), doc + Offset(w * 0.04f, h * 0.745f), Size(w * 0.47f, h * 0.012f), CornerRadius(w * 0.006f))
        drawRoundRect(lineColor.copy(alpha = 0.55f), doc + Offset(w * 0.04f, h * 0.781f), Size(w * 0.40f, h * 0.012f), CornerRadius(w * 0.006f))

        // right insight pane
        val pane = Offset(w * 0.64f, h * 0.11f)
        val paneSize = Size(w * 0.305f, h * 0.37f)
        drawRoundRect(Color(0xFF1D302E), pane, paneSize, CornerRadius(w * 0.018f))
        drawRoundRect(Color(0xFFE9F3F2), pane + Offset(w * 0.028f, h * 0.04f), Size(w * 0.13f, h * 0.022f), CornerRadius(w * 0.006f))
        val bars = listOf(0.34f, 0.55f, 0.43f, 0.72f, 0.60f, 0.9f)
        bars.forEachIndexed { i, frac ->
            val bw = w * 0.028f
            val x = pane.x + w * 0.032f + i * w * 0.042f
            val base = pane.y + h * 0.32f
            drawRoundRect(if (i == bars.lastIndex) Color(0xFF39C5BB) else Color(0xFF2F5A56), Offset(x, base - h * 0.20f * frac), Size(bw, h * 0.20f * frac), CornerRadius(w * 0.006f))
        }
        // right note cards
        val card1 = Offset(w * 0.64f, h * 0.51f)
        drawRoundRect(Color(0xFF243D3A), card1, Size(w * 0.305f, h * 0.16f), CornerRadius(w * 0.018f))
        drawCircle(Color(0xFF39C5BB), radius = w * 0.018f, center = card1 + Offset(w * 0.055f, h * 0.08f))
        drawRoundRect(Color(0xFF9DB1AF), card1 + Offset(w * 0.105f, h * 0.05f), Size(w * 0.13f, h * 0.018f), CornerRadius(w * 0.007f))
        drawRoundRect(Color(0xFF55706D), card1 + Offset(w * 0.105f, h * 0.092f), Size(w * 0.16f, h * 0.013f), CornerRadius(w * 0.006f))
        val card2 = Offset(w * 0.64f, h * 0.70f)
        drawRoundRect(Color(0xFF1D302E), card2, Size(w * 0.305f, h * 0.20f), CornerRadius(w * 0.018f))
        drawRoundRect(Color(0xFF39C5BB).copy(alpha = 0.25f), card2 + Offset(w * 0.032f, h * 0.04f), Size(w * 0.241f, h * 0.045f), CornerRadius(w * 0.01f), style = Stroke(w * 0.0022f))
        drawRoundRect(Color(0xFF55706D), card2 + Offset(w * 0.032f, h * 0.125f), Size(w * 0.14f, h * 0.013f), CornerRadius(w * 0.006f))
    }
}
