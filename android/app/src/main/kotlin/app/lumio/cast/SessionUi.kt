package app.lumio.cast

import android.view.Surface
import android.view.MotionEvent
import androidx.compose.ui.graphics.ImageBitmap
import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.OverlayControl
import app.lumio.cast.session.TouchEngine
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.Viewport
import app.lumio.core.PadState
import app.lumio.core.RemoteDevice
import app.lumio.core.SessionStats
import app.lumio.core.ViewerState
import kotlinx.coroutines.flow.StateFlow

/**
 * Everything the session composables read or change. [ViewerController] is the live implementation;
 * the same UI also runs against an offline presentation state on the JVM so screenshots exercise
 * the real layout, tokens and overlays without a network or a phone.
 */
interface SessionUi {
    val stateFlow: StateFlow<ViewerState>
    /** A picture of this connection has been on the screen. [ViewerState.hasPicture] is earlier: it only says that one has arrived. */
    val pictureShown: Boolean
    fun setSurface(surface: Surface?)
    val device: RemoteDevice
    val preferences: AppSettings
    val engine: TouchEngine
    val touchMode: TouchMode
    val zoomOnly: Boolean
    var viewport: Viewport
    var padLayout: OverlayLayout
    var keyLayout: OverlayLayout
    var padVisible: Boolean
    var keysVisible: Boolean
    var padEditing: Boolean
    var keysEditing: Boolean
    var editingPadId: Int?
    var editingKeyId: Int?
    var keyboardOpen: Boolean
    var sheetOpen: Boolean
    var qualityOpen: Boolean
    var layoutPanelOpen: Boolean
    val mouseCaptured: Boolean
    var notice: String?
    val cursorVisible: Boolean
    val cursorBitmap: ImageBitmap?
    /** The point of the picture that lies on the pointer position. */
    val cursorHotX: Int
    val cursorHotY: Int
    /** The other side shows no pointer, as in a game. */
    val pointerHidden: Boolean
    val pointerU: Float
    val pointerV: Float
    val showStats: Boolean
    val smooth: Boolean
    val audioOn: Boolean
    /** The limits of this session; the ones for later sessions are in the settings. */
    val bitrateNow: Int
    val fpsNow: Int
    fun engineMs(): Long
    fun changeTouchMode(mode: TouchMode)
    fun changeZoomOnly(on: Boolean)
    fun changeKeysVisible(on: Boolean)
    fun changeSmooth(on: Boolean)
    fun setAudio(on: Boolean)
    /** Local view-only mode: stops sending input and clipboard while the picture keeps playing. */
    fun changeViewOnly(on: Boolean)
    /** Silences the host's speakers without stopping the audio stream. */
    fun changeMuteHost(on: Boolean)
    /** Asks the host to lock itself when this viewing session ends. */
    fun changeLockOnEnd(on: Boolean)
    fun setBitrate(kbps: Int)
    fun setFps(fps: Int)
    fun setStats(on: Boolean)
    fun toggleFill()
    fun resetZoom()
    fun resetPad()
    fun resetKeys()
    fun savePad(layout: OverlayLayout)
    fun saveKeys(layout: OverlayLayout)
    /** Asks the platform to capture a physical mouse/touchpad pointer for relative control. */
    fun toggleMouseCapture()
    /** Motion delivered to the view that owns pointer capture: relative axes, buttons and wheel. */
    fun capturedPointerEvent(event: MotionEvent): Boolean
    fun releaseMouseCapture()
    fun releasePhysicalPad()
    fun sendKey(vk: Int)
    fun sendChord(keys: List<Int>)
    /** Id of the macro currently sending keys, if any. Tapping it again stops it. */
    val runningMacroId: Int?
    fun toggleMacro(control: OverlayControl)
    fun sendText(text: String)
    fun sendPad(state: PadState)
    fun statsLine(s: SessionStats): String
}
