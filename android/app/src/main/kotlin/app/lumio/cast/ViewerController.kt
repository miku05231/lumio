package app.lumio.cast

import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.graphics.BitmapFactory
import android.media.AudioAttributes
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.os.VibrationEffect
import android.os.Vibrator
import android.provider.MediaStore
import android.view.InputDevice
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.Surface
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import app.lumio.cast.media.AudioPlayer
import app.lumio.cast.media.SoundGate
import app.lumio.cast.media.VideoDecoder
import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.TouchEngine
import app.lumio.cast.session.TouchMode
import app.lumio.cast.session.TouchOutput
import app.lumio.cast.session.RemotePointer
import app.lumio.cast.session.Viewport
import app.lumio.cast.session.Vk
import app.lumio.cast.session.KeyMap
import app.lumio.cast.session.MacroAction
import app.lumio.cast.session.ControlKind
import app.lumio.cast.session.OverlayControl
import app.lumio.core.Log
import app.lumio.core.CursorShape
import app.lumio.core.LumioNode
import app.lumio.core.PadButton
import app.lumio.core.PadState
import app.lumio.core.RemoteDevice
import app.lumio.core.SessionPhase
import app.lumio.core.SessionStats
import app.lumio.core.StreamRequest
import app.lumio.core.TouchPhase
import app.lumio.core.ViewerHooks
import app.lumio.core.ViewerSession
import app.lumio.core.ViewerState
import kotlin.math.max
import kotlin.math.abs
import kotlin.math.roundToInt
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/**
 * One outgoing viewer session and all its local state. Touch, pointer, keyboard, overlay and physical
 * controller events are translated here; the pure gesture arithmetic lives in [TouchEngine].
 */
class ViewerController(
    private val app: Context,
    private val node: LumioNode,
    private val settings: SettingsStore,
    override val device: RemoteDevice,
    request: StreamRequest,
    private val onProblem: (String) -> Unit,
) : SessionUi {
    val decoder: VideoDecoder = VideoDecoder({ pictureShown = it }, { codec -> notice = "这台手机无法解码 ${codec.label}" })
    private val sound = SoundGate(try { AudioPlayer(app) } catch (e: Exception) { null }, request.audio)
    val session: ViewerSession
    override val stateFlow: kotlinx.coroutines.flow.StateFlow<ViewerState> get() = session.state
    private var attachedSurface: Surface? = null

    override fun setSurface(surface: Surface?) {
        attachedSurface = surface
        // While the activity is paused the decoder stays released. The surface callback from
        // becoming visible again, or pausePlayback()'s explicit resume, re-attaches it.
        if (surface == null || paused || closed) decoder.setSurface(null) else decoder.setSurface(surface)
    }
    val state: ViewerState get() = session.state.value
    val fingerprint: String get() = device.fingerprint
    override val preferences: AppSettings get() = settings.values.value
    private val prefs = settings.device(device.fingerprint)
    private val main = Handler(Looper.getMainLooper())
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val vibrator = app.getSystemService(Vibrator::class.java)
    private var closed = false
    private var ticker: Job? = null
    private var paused = false
    private var locksWanted = false
    private val streamLocks = StreamLocks(app)
    private var macroJob: Job? = null
    private var macroToken: Any? = null
    override var runningMacroId: Int? by mutableStateOf(null)
        private set

    private val clips: ClipboardManager? = app.getSystemService(ClipboardManager::class.java)
    private val clipListener = ClipboardManager.OnPrimaryClipChangedListener { shareClip() }
    /** Only what is copied during the session is sent, never what was there before. */
    private var lastClip = System.currentTimeMillis()

    // Local view state
    override var pictureShown by mutableStateOf(false)
        private set
    override var viewport by mutableStateOf(Viewport(fill = settings.values.value.fill))
    override var touchMode by mutableStateOf(prefs.mode)
        private set
    override var padLayout by mutableStateOf(prefs.pad ?: OverlayLayout.gamepad)
    override var keyLayout by mutableStateOf(prefs.keys ?: OverlayLayout.keys)
    override var padVisible by mutableStateOf(false)
    override var keysVisible by mutableStateOf(prefs.showKeys)
    override var padEditing by mutableStateOf(false)
    override var keysEditing by mutableStateOf(false)
    override var editingKeyId by mutableStateOf<Int?>(null)
    override var editingPadId by mutableStateOf<Int?>(null)
    override var keyboardOpen by mutableStateOf(false)
    override var sheetOpen by mutableStateOf(false)
    override var qualityOpen by mutableStateOf(false)
    override var layoutPanelOpen by mutableStateOf(false)
    override var mouseCaptured by mutableStateOf(false)
    override var notice by mutableStateOf<String?>(null)
    override var cursorVisible by mutableStateOf(false)
    override var cursorBitmap by mutableStateOf<ImageBitmap?>(null)
    private var cursorShape: CursorShape? = null
    override var cursorHotX by mutableStateOf(0)
        private set
    override var cursorHotY by mutableStateOf(0)
        private set
    override var pointerHidden by mutableStateOf(false)
        private set
    private val pointer = RemotePointer()
    override var pointerU by mutableStateOf(0.5f)
    override var pointerV by mutableStateOf(0.5f)
    override var showStats by mutableStateOf(settings.values.value.showStats)
    override var smooth by mutableStateOf(settings.values.value.smooth)
    override var audioOn by mutableStateOf(request.audio)
    override var bitrateNow by mutableStateOf(request.bitrateKbps)
        private set
    override var fpsNow by mutableStateOf(settings.values.value.fps)
        private set
    override var zoomOnly by mutableStateOf(false)
        private set
    override fun changeZoomOnly(on: Boolean) { zoomOnly = on; engine.zoomOnly = on }
    private val density = app.resources.displayMetrics.density

    override val engine = TouchEngine(density, object : TouchOutput {
        override fun touch(slot: Int, phase: TouchPhase, x: Float, y: Float, pressure: Float) {
            val vp = viewport
            session.touch(slot, phase, vp.u(x).coerceIn(0.0, 1.0), vp.v(y).coerceIn(0.0, 1.0), pressure.coerceIn(0f, 1f).toDouble())
        }

        override fun pointerTo(x: Float, y: Float) {
            val vp = viewport
            val u = vp.u(x).coerceIn(0.0, 1.0)
            val v = vp.v(y).coerceIn(0.0, 1.0)
            pointer.to(u.toFloat(), v.toFloat())
            showPointer()
            session.pointerAbsolute(u, v)
        }

        override fun pointerBy(dx: Float, dy: Float) {
            val vp = viewport
            val sx = if (vp.width > 0f) vp.videoWidth / vp.width else 1f
            val sy = if (vp.height > 0f) vp.videoHeight / vp.height else 1f
            movePointer(dx * sx, dy * sy)
        }

        override fun button(button: Int, down: Boolean) =
            if (pointer.click(SystemClock.uptimeMillis())) session.button(button, down, pointer.u.toDouble(), pointer.v.toDouble()) else session.button(button, down)
        override fun wheel(vertical: Int, horizontal: Int) { session.wheel(vertical, horizontal) }
        override fun transform(factor: Float, focusX: Float, focusY: Float, dx: Float, dy: Float) {
            viewport = viewport.transformed(factor, focusX, focusY, dx, dy)
        }

        override fun toggleKeyboard() {
            keyboardOpen = !keyboardOpen
            if (keyboardOpen) { sheetOpen = false }
        }

        // The 16 ms ticker below advances flings and two-finger gestures while the engine is busy.
        override fun tick() = Unit
    })

    init {
        val hooks = object : ViewerHooks {
            override fun onCursor(shape: CursorShape) { main.post { applyCursor(shape) } }
            override fun onClipboardText(text: String) { main.post { copyText(text) } }
            override fun onClipboardImage(png: ByteArray) { main.post { copyImage(png) } }
            override fun onRumble(pad: Int, low: Int, high: Int) { main.post { rumble(low, high) } }
            override fun onNotice(text: String) { main.post { notice = text; onProblem(text) } }
        }
        session = node.connect(device, request, decoder, sound, hooks)
        try { clips?.addPrimaryClipChangedListener(clipListener) } catch (_: Exception) {}
        engine.mode = touchMode
        engine.pointerSpeed = settings.values.value.pointerSpeed
        engine.naturalScroll = settings.values.value.naturalScroll
        decoder.smooth = smooth
        ticker = scope.launch {
            while (!closed) {
                delay(16)
                if (engine.busy) engine.tick(SystemClock.uptimeMillis())
            }
        }
        // Hold both Wi-Fi locks for as long as a picture or audio can flow. The low-latency lock
        // only operates in the foreground; the high-performance one covers the rest of the time.
        // Some devices or policies refuse either lock, so every step is best-effort.
        scope.launch {
            var screen: String? = null
            var live = false
            session.state.collect { value ->
                val streams = value.phase == SessionPhase.STREAMING
                if (streams && (!live || value.displayId != screen)) {
                    // Another screen or a new connection: where its pointer is has to be found out again.
                    pointer.reset()
                    pointerHidden = false
                }
                live = streams
                if (streams) screen = value.displayId
                // A paused viewer keeps receiving/decoding while the screen is off, but must not
                // keep the Wi-Fi radio pinned: a later stats update must not silently reacquire.
                locksWanted = !paused && (value.phase == SessionPhase.STREAMING || value.phase == SessionPhase.RECONNECTING)
                if (locksWanted) streamLocks.acquire() else streamLocks.release()
                if (!locksWanted) stopMacro()
                if (value.phase != SessionPhase.STREAMING) try { vibrator?.cancel() } catch (_: Exception) {}
            }
        }
    }

    override fun engineMs(): Long = SystemClock.uptimeMillis()

    override fun changeTouchMode(mode: TouchMode) {
        if (touchMode == mode) return
        touchMode = mode
        engine.mode = mode
        pointer.reset()
        settings.updateDevice(fingerprint) { it.copy(mode = mode) }
    }

    override fun toggleFill() {
        val next = !viewport.fill
        viewport = viewport.copy(fill = next, zoom = 1f, panX = 0f, panY = 0f).bounded()
    }

    override fun resetZoom() { viewport = viewport.copy(zoom = 1f, panX = 0f, panY = 0f).bounded() }

    override fun setBitrate(kbps: Int) {
        bitrateNow = kbps
        session.setBitrate(kbps)
    }

    override fun setFps(fps: Int) {
        val hz: Float? = try {
            @Suppress("DEPRECATION")
            app.getSystemService(android.hardware.display.DisplayManager::class.java)
                ?.getDisplay(android.view.Display.DEFAULT_DISPLAY)?.refreshRate
        } catch (_: Exception) { null }
        fpsNow = fps
        session.setFps(DisplayPolicy.frameRate(hz, fps))
    }

    override fun setAudio(on: Boolean) {
        audioOn = on
        settings.update { it.copy(playAudio = on) }
        session.setAudio(on)
        sound.on = on
    }

    override fun changeViewOnly(on: Boolean) {
        if (on) {
            // Drop local holds first: releaseAll() travels while the old mode still allows input.
            stopMacro()
            releasePhysicalPad()
            releaseMouseCapture()
            try { engine.cancel() } catch (_: Exception) {}
        }
        session.setViewOnly(on)
    }

    override fun changeMuteHost(on: Boolean) {
        if (state.controlling && !state.watching) session.setMuteHost(on)
    }

    override fun changeLockOnEnd(on: Boolean) {
        if (state.controlling && !state.watching && state.caps.lockOnEnd) session.setLockOnEnd(on)
    }

    override fun changeSmooth(on: Boolean) {
        smooth = on
        decoder.smooth = on
    }

    override fun setStats(on: Boolean) {
        showStats = on
    }

    override fun changeKeysVisible(on: Boolean) {
        if (!on) stopMacro()
        keysVisible = on
        settings.updateDevice(fingerprint) { it.copy(showKeys = on) }
    }

    override fun savePad(layout: OverlayLayout) {
        padLayout = layout
        settings.updateDevice(fingerprint) { it.copy(pad = layout) }
    }

    override fun saveKeys(layout: OverlayLayout) {
        keyLayout = layout
        settings.updateDevice(fingerprint) { it.copy(keys = layout) }
    }

    override fun resetPad() = savePad(OverlayLayout.gamepad)
    override fun resetKeys() = saveKeys(OverlayLayout.keys)

    override fun toggleMouseCapture() {
        mouseCaptured = !mouseCaptured
        if (mouseCaptured) {
            sheetOpen = false
            notice = "鼠标已交给远端 · 轻触屏幕可释放"
        }
    }

    override fun releaseMouseCapture() {
        if (mouseCaptured) { mouseCaptured = false; notice = "已释放鼠标" }
    }

    fun keyEvent(event: KeyEvent): Boolean {
        if (closed) return false
        val s = state
        if (!canSend(s)) return false
        if (keyboardOpen) return false // local text field / IME owns the keyboard
        if (event.keyCode == KeyEvent.KEYCODE_BACK) return false
        if (event.action != KeyEvent.ACTION_DOWN && event.action != KeyEvent.ACTION_UP) return false
        val vk = KeyMap.virtualKey(event.keyCode) ?: return false
        pointer.acted(SystemClock.uptimeMillis())
        session.key(vk, KeyMap.scanCode(event.keyCode), event.action == KeyEvent.ACTION_DOWN)
        return true
    }

    override fun sendText(text: String) {
        if (text.isNotEmpty()) session.sendText(text)
    }

    fun sendBackspace() {
        session.key(Vk.BACK, 0, true)
        session.key(Vk.BACK, 0, false)
    }

    override fun sendPad(state: PadState) { session.gamepad(0, state) }

    /** Press and release one virtual key, for the keyboard panel and quick-key buttons. */
    override fun sendKey(vk: Int) {
        val s = state
        if (closed || !canSend(s)) return
        pointer.acted(SystemClock.uptimeMillis())
        session.key(vk, 0, true)
        session.key(vk, 0, false)
    }

    /** Press every key of a saved shortcut in order and let go in reverse. */
    override fun sendChord(keys: List<Int>) {
        val s = state
        if (closed || keys.isEmpty() || !canSend(s)) return
        pointer.acted(SystemClock.uptimeMillis()); session.chord(*keys.toIntArray())
    }

    /**
     * Runs one validated macro at a time. A second tap on the same control, hiding the shortcuts,
     * leaving the stream or closing the session cancels it and releases every key it pressed.
     */
    override fun toggleMacro(control: OverlayControl) {
        if (closed) return
        if (runningMacroId == control.id) { stopMacro(); return }
        val s = state
        if (control.kind != ControlKind.MACRO || !OverlayLayout.validMacro(control.macro)) return
        if (!canSend(s)) return
        stopMacro()
        val token = Any()
        macroToken = token
        runningMacroId = control.id
        val steps = control.macro.toList()
        macroJob = scope.launch {
            val held = ArrayList<Int>()
            try {
                for (step in steps) when (step.action) {
                    MacroAction.DOWN -> { session.key(step.key, 0, true); held.add(step.key) }
                    MacroAction.UP -> {
                        session.key(step.key, 0, false)
                        val at = held.lastIndexOf(step.key)
                        if (at >= 0) held.removeAt(at)
                    }
                    MacroAction.TAP -> {
                        session.key(step.key, 0, true)
                        try { delay(OverlayLayout.TAP_HOLD_MS.toLong()) } finally { session.key(step.key, 0, false) }
                    }
                    MacroAction.PAUSE -> delay(step.ms.toLong())
                }
            } finally {
                for (key in held.distinct()) session.key(key, 0, false)
                if (macroToken === token) {
                    macroToken = null
                    runningMacroId = null
                }
            }
        }
    }

    private fun stopMacro() {
        val job = macroJob
        macroToken = null
        macroJob = null
        runningMacroId = null
        job?.cancel()
    }

    // --------------------------------------------------------- physical gamepad

    private var padMask = 0
    private var hatMask = 0
    private var padLx = 0
    private var padLy = 0
    private var padRx = 0
    private var padRy = 0
    private var padLt = 0
    private var padRt = 0

    private fun pushPhysicalPad() {
        val s = state
        if (closed || !canSend(s)) return
        session.gamepad(0, PadState(padMask or hatMask, padLt, padRt, padLx, padLy, padRx, padRy))
    }

    /** One local gate for every path that can send input. The core repeats these checks. */
    private fun canSend(s: ViewerState): Boolean =
        s.phase == SessionPhase.STREAMING && !s.viewOnly && s.controlling && !s.watching && s.caps.input

    private fun gamepadButton(keyCode: Int): Int? = when (keyCode) {
        KeyEvent.KEYCODE_BUTTON_A -> PadButton.A
        KeyEvent.KEYCODE_BUTTON_B -> PadButton.B
        KeyEvent.KEYCODE_BUTTON_X -> PadButton.X
        KeyEvent.KEYCODE_BUTTON_Y -> PadButton.Y
        KeyEvent.KEYCODE_BUTTON_L1 -> PadButton.LB
        KeyEvent.KEYCODE_BUTTON_R1 -> PadButton.RB
        KeyEvent.KEYCODE_BUTTON_THUMBL -> PadButton.L3
        KeyEvent.KEYCODE_BUTTON_THUMBR -> PadButton.R3
        KeyEvent.KEYCODE_BUTTON_START -> PadButton.START
        KeyEvent.KEYCODE_BUTTON_SELECT -> PadButton.BACK
        KeyEvent.KEYCODE_BUTTON_MODE -> PadButton.GUIDE
        KeyEvent.KEYCODE_DPAD_UP -> PadButton.UP
        KeyEvent.KEYCODE_DPAD_DOWN -> PadButton.DOWN
        KeyEvent.KEYCODE_DPAD_LEFT -> PadButton.LEFT
        KeyEvent.KEYCODE_DPAD_RIGHT -> PadButton.RIGHT
        else -> null
    }

    /** Physical controller buttons and D-pad. Returns true when the event belonged to a controller. */
    fun gamepadKeyEvent(event: KeyEvent): Boolean {
        if (!event.isFromSource(InputDevice.SOURCE_GAMEPAD) && !event.isFromSource(InputDevice.SOURCE_JOYSTICK) &&
            !event.isFromSource(InputDevice.SOURCE_DPAD)) return false
        val bit = gamepadButton(event.keyCode) ?: return false
        if (event.action == KeyEvent.ACTION_DOWN) {
            val first = padMask and bit == 0
            padMask = padMask or bit
            if (first && event.repeatCount == 0) pushPhysicalPad()
        } else if (event.action == KeyEvent.ACTION_UP) {
            padMask = padMask and bit.inv()
            pushPhysicalPad()
        }
        return true
    }

    /** Left/right sticks, triggers and hat axes of a physical controller. */
    fun gamepadMotionEvent(event: MotionEvent): Boolean {
        if (!event.isFromSource(InputDevice.SOURCE_GAMEPAD) && !event.isFromSource(InputDevice.SOURCE_JOYSTICK)) return false
        fun axis(a: Int) = event.getAxisValue(a)
        fun signed(v: Float): Int = if (abs(v) < 0.12f) 0 else (v.coerceIn(-1f, 1f) * 32767f).toInt()
        padLx = signed(axis(MotionEvent.AXIS_X))
        padLy = signed(-axis(MotionEvent.AXIS_Y))
        padRx = signed(axis(MotionEvent.AXIS_Z))
        padRy = signed(-axis(MotionEvent.AXIS_RZ))
        // Some controllers call their triggers brake and gas.
        padLt = (max(axis(MotionEvent.AXIS_LTRIGGER), axis(MotionEvent.AXIS_BRAKE)).coerceIn(0f, 1f) * 255f).toInt()
        padRt = (max(axis(MotionEvent.AXIS_RTRIGGER), axis(MotionEvent.AXIS_GAS)).coerceIn(0f, 1f) * 255f).toInt()
        // The D-pad of most controllers comes as an axis, not as keys.
        hatMask = PadRules.hat(axis(MotionEvent.AXIS_HAT_X), axis(MotionEvent.AXIS_HAT_Y))
        pushPhysicalPad()
        return true
    }

    override fun releasePhysicalPad() {
        padMask = 0; hatMask = 0; padLx = 0; padLy = 0; padRx = 0; padRy = 0; padLt = 0; padRt = 0
        pushPhysicalPad()
    }

    // ---------------------------------------------------------- physical mouse

    private var lastMouseX = 0f
    private var lastMouseY = 0f

    private fun canCapture(): Boolean {
        if (closed || !mouseCaptured) return false
        val s = state
        return s.phase == SessionPhase.STREAMING && !s.viewOnly && s.caps.input
    }

    /** Physical mouse / touchpad events while capture is on. Returns true when consumed. */
    fun mouseTouchEvent(event: MotionEvent): Boolean {
        if (!canCapture()) return false
        if (event.source and InputDevice.SOURCE_MOUSE != InputDevice.SOURCE_MOUSE) return false
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                lastMouseX = event.x; lastMouseY = event.y
                val b = when (event.actionButton) {
                    MotionEvent.BUTTON_SECONDARY -> 2
                    MotionEvent.BUTTON_TERTIARY -> 3
                    else -> 1
                }
                session.button(b, true)
                return true
            }
            MotionEvent.ACTION_UP -> {
                val b = when (event.actionButton) {
                    MotionEvent.BUTTON_SECONDARY -> 2
                    MotionEvent.BUTTON_TERTIARY -> 3
                    else -> 1
                }
                session.button(b, false)
                return true
            }
            MotionEvent.ACTION_MOVE -> {
                val dx = event.x - lastMouseX; val dy = event.y - lastMouseY
                lastMouseX = event.x; lastMouseY = event.y
                if (dx != 0f || dy != 0f) movePointer(dx * 1.6f, dy * 1.6f)
                return true
            }
        }
        return false
    }

    fun mouseGenericEvent(event: MotionEvent): Boolean {
        if (!canCapture()) return false
        if (!event.isFromSource(InputDevice.SOURCE_MOUSE) && !event.isFromSource(InputDevice.SOURCE_TOUCHPAD)) return false
        when (event.actionMasked) {
            MotionEvent.ACTION_SCROLL -> {
                val v = (event.getAxisValue(MotionEvent.AXIS_VSCROLL) * 120f).roundToInt()
                val h = (event.getAxisValue(MotionEvent.AXIS_HSCROLL) * 120f).roundToInt()
                if (v != 0 || h != 0) session.wheel(v, h)
                return true
            }
            MotionEvent.ACTION_HOVER_MOVE -> {
                val rx = event.getAxisValue(MotionEvent.AXIS_RELATIVE_X)
                val ry = event.getAxisValue(MotionEvent.AXIS_RELATIVE_Y)
                if (rx != 0f || ry != 0f) movePointer(rx * 1.6f, ry * 1.6f)
                return true
            }
        }
        return false
    }

    /** Events delivered through Android pointer capture: relative axes, buttons and the scroll wheel. */
    override fun capturedPointerEvent(event: MotionEvent): Boolean {
        if (!canCapture()) return false
        when (event.actionMasked) {
            MotionEvent.ACTION_MOVE, MotionEvent.ACTION_HOVER_MOVE -> {
                val rx = event.getAxisValue(MotionEvent.AXIS_RELATIVE_X)
                val ry = event.getAxisValue(MotionEvent.AXIS_RELATIVE_Y)
                if (rx != 0f || ry != 0f) movePointer(rx * 1.6f, ry * 1.6f)
                return true
            }
            MotionEvent.ACTION_BUTTON_PRESS, MotionEvent.ACTION_BUTTON_RELEASE -> {
                val b = when (event.actionButton) {
                    MotionEvent.BUTTON_SECONDARY -> 2
                    MotionEvent.BUTTON_TERTIARY -> 3
                    MotionEvent.BUTTON_PRIMARY -> 1
                    else -> return false
                }
                session.button(b, event.actionMasked == MotionEvent.ACTION_BUTTON_PRESS)
                return true
            }
            MotionEvent.ACTION_SCROLL -> {
                val v = (event.getAxisValue(MotionEvent.AXIS_VSCROLL) * 120f).roundToInt()
                val h = (event.getAxisValue(MotionEvent.AXIS_HSCROLL) * 120f).roundToInt()
                if (v != 0 || h != 0) session.wheel(v, h)
                return true
            }
            MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP -> return mouseTouchEvent(event)
        }
        return false
    }

    // ------------------------------------------------------------- app lifecycle

    /**
     * Activity went to the background (not into picture-in-picture). Stop local sound, release
     * held input and the decoder surface, and drop the radio locks until the activity returns.
     * The network session keeps its state so resuming does not need to pair or reconnect.
     */
    fun pausePlayback() {
        if (closed || paused) return
        paused = true
        streamLocks.release()
        stopMacro()
        try { session.releaseAll() } catch (_: Exception) {}
        try { engine.cancel() } catch (_: Exception) {}
        releasePhysicalPad()
        if (mouseCaptured) releaseMouseCapture()
        try { vibrator?.cancel() } catch (_: Exception) {}
        try { sound.paused = true } catch (_: Exception) {}
        try { decoder.setSurface(null) } catch (_: Exception) {}
    }

    /** Activity is visible again: reattach the picture surface, restart sound and restore the locks. */
    fun resumePlayback() {
        if (closed || !paused) return
        paused = false
        val surface = attachedSurface
        try {
            if (surface != null && surface.isValid) decoder.setSurface(surface) else decoder.setSurface(null)
        } catch (_: Exception) {}
        try { sound.paused = false } catch (_: Exception) {}
        val phase = session.state.value.phase
        locksWanted = phase == SessionPhase.STREAMING || phase == SessionPhase.RECONNECTING
        if (locksWanted) streamLocks.acquire()
    }

    // ------------------------------------------------------------ host callbacks

    private fun applyCursor(shape: CursorShape) {
        if (closed) return
        val previous = cursorShape
        val png = shape.png
        // The session fills in the picture of a shape that was sent before; the same picture is not decoded twice.
        if (png != null && (previous?.png !== png || cursorBitmap == null)) {
            cursorBitmap = try { BitmapFactory.decodeByteArray(png, 0, png.size)?.asImageBitmap() } catch (_: Exception) { null }
        }
        if (png != null) { cursorShape = shape; cursorHotX = shape.hotX; cursorHotY = shape.hotY }
        pointer.shown(shape.visible, SystemClock.uptimeMillis())
        pointerHidden = !shape.visible
        cursorVisible = shape.visible && cursorBitmap != null
    }

    private fun showPointer() { pointerU = pointer.u; pointerV = pointer.v }

    /** By pixels of the picture, from a finger or from a mouse at this phone. */
    private fun movePointer(dx: Float, dy: Float) {
        val vp = viewport
        pointer.by(dx, dy, vp.videoWidth, vp.videoHeight, SystemClock.uptimeMillis(), session::pointerAbsolute, session::pointerRelative)
        showPointer()
    }

    // ------------------------------------------------------------ the clipboard of this phone

    /** Sends what was copied on this phone. Android lets only the app in front look, so coming back asks again. */
    fun shareClip() {
        if (closed || paused || !settings.values.value.allowClipboard || state.phase != SessionPhase.STREAMING) return
        try {
            val about = clips?.primaryClipDescription ?: return
            if (!ClipRule.isNew(about, lastClip)) return
            lastClip = about.timestamp
            if (!ClipRule.maySend(about)) return
            val item = clips.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0) ?: return
            val picture = item.uri?.takeIf { about.hasMimeType("image/*") }
            if (picture == null) { item.text?.toString()?.takeIf { it.isNotEmpty() }?.let(session::sendClipboardText); return }
            scope.launch(Dispatchers.IO) {
                try {
                    val size = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                    app.contentResolver.openInputStream(picture)?.use { BitmapFactory.decodeStream(it, null, size) }
                    if (size.outWidth <= 0 || size.outWidth.toLong() * size.outHeight > ClipRule.MAX_PIXELS) return@launch
                    val image = app.contentResolver.openInputStream(picture)?.use { BitmapFactory.decodeStream(it) } ?: return@launch
                    val png = java.io.ByteArrayOutputStream().also { image.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }
                    session.sendClipboardImage(png.toByteArray())
                } catch (e: Exception) { Log.w("ViewerController", "clipboard picture: ${e.message}") }
            }
        } catch (e: Exception) { Log.w("ViewerController", "clipboard: ${e.message}") }
    }

    private fun copyText(text: String) {
        try {
            app.getSystemService(ClipboardManager::class.java)?.setPrimaryClip(ClipData.newPlainText("流光", text))
            notice = "电脑的剪贴板已复制"
        } catch (e: Exception) { notice = "无法写入剪贴板：${e.message}" }
    }

    private fun copyImage(png: ByteArray) {
        try {
            val bmp = BitmapFactory.decodeByteArray(png, 0, png.size) ?: return
            val values = ContentValues().apply {
                put(MediaStore.Images.Media.DISPLAY_NAME, "lumio-clip-${System.currentTimeMillis()}.png")
                put(MediaStore.Images.Media.MIME_TYPE, "image/png")
                put(MediaStore.Images.Media.RELATIVE_PATH, "Pictures/Lumio")
                put(MediaStore.Images.Media.IS_PENDING, 1)
            }
            val uri = app.contentResolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values) ?: return
            app.contentResolver.openOutputStream(uri)?.use { bmp.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }
            values.clear(); values.put(MediaStore.Images.Media.IS_PENDING, 0)
            app.contentResolver.update(uri, values, null, null)
            app.getSystemService(ClipboardManager::class.java)?.setPrimaryClip(ClipData.newUri(app.contentResolver, "流光图片", uri))
            notice = "电脑的图片已复制"
        } catch (e: Exception) { notice = "无法接收剪贴板图片：${e.message}" }
    }

    private fun rumble(low: Int, high: Int) {
        val strength = max(low, high)
        try {
            // One that was still on its way when the session ended would never be stopped.
            if (strength <= 0 || closed || paused) { vibrator?.cancel(); return }
            if (!settings.values.value.haptics) return
            // The other side speaks up only when the strength changes: go on until then.
            vibrator?.vibrate(VibrationEffect.createWaveform(longArrayOf(1000), intArrayOf(PadRules.amplitude(strength)), 0))
        } catch (_: Exception) {}
    }

    override fun statsLine(s: SessionStats): String =
        "${s.fps.toInt()} fps · ${"%.1f".format(s.mbps)} Mbps · ${s.totalMs.toInt()} ms"

    /**
     * Ends the session. To stop a decoder can take longer than a few frames, and the main thread has the way home to draw, so that part has a thread
     * of its own. It is safe there:
     * - From [closed] on no surface is handed to the decoder and no input is sent, and [scope] can take no lock any more.
     * - The decoder forgets its codec in the same locked step that frees it. This thread, the session's thread at its end and surfaceDestroyed may come
     *   in any order: the first one frees it, the others find nothing.
     * - surfaceDestroyed still ends in decoder.setSurface(null), which waits for that lock. The surface goes only after the codec has let go of it.
     * - A session that begins at once has a decoder, a player and a surface of its own.
     */
    fun dispose() {
        if (closed) return
        stopMacro()
        closed = true
        ticker?.cancel()
        try { engine.cancel() } catch (_: Exception) {}
        try { session.close() } catch (_: Exception) {}
        try { clips?.removePrimaryClipChangedListener(clipListener) } catch (_: Exception) {}
        try { vibrator?.cancel() } catch (_: Exception) {}
        scope.cancel()
        Thread({
            streamLocks.release()
            try { sound.stop() } catch (_: Exception) {}
            try { decoder.release() } catch (_: Exception) {}
        }, "lumio-viewer-end").start()
    }
}
