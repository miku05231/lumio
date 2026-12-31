package app.lumio.cast

import android.app.PictureInPictureParams
import android.annotation.SuppressLint
import android.content.Intent
import android.content.res.Configuration
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.util.Rational
import android.view.KeyEvent
import android.view.MotionEvent
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import app.lumio.cast.files.SharedFiles
import app.lumio.cast.service.NotificationHelper
import app.lumio.cast.ui.LumioRoot

/** One window for the whole app: edge-to-edge Compose, share intents and picture-in-picture. */
class MainActivity : ComponentActivity() {
    private val runtime: LumioRuntime get() = (application as LumioApplication).runtime

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.auto(Color.TRANSPARENT, Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.auto(Color.TRANSPARENT, Color.TRANSPARENT),
        )
        // After a rotation the same intent comes again; it was dealt with the first time.
        if (savedInstanceState == null) handleShareIntent(intent)
        setContent { LumioRoot(runtime) }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleShareIntent(intent)
    }

    private fun handleShareIntent(intent: Intent?) {
        if (intent == null) return
        // What another app puts into the intent may not even be readable.
        val tab = try { intent.getStringExtra(NotificationHelper.EXTRA_TAB) } catch (_: Exception) { null }
        if (tab != null) runtime.requestedTab.value = tab
        if (intent.action == Intent.ACTION_SEND || intent.action == Intent.ACTION_SEND_MULTIPLE) {
            val files = try { SharedFiles.readIntent(this, intent) } catch (_: Exception) { emptyList() }
            if (files.isNotEmpty()) runtime.offerSharedFiles(files)
        }
    }

    /**
     * Hardware keys first go to the connected host. Controllers never type into a local text
     * field, and the session's text field owns the keyboard while the Chinese input panel is up;
     * Back, media keys and other unclaimed keys still reach the system through super.
     */
    @SuppressLint("RestrictedApi")
    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        val viewer = runtime.viewer
        if (viewer != null && !runtime.inPip) {
            if (viewer.gamepadKeyEvent(event)) return true
            if (viewer.keyEvent(event)) return true
        }
        return super.dispatchKeyEvent(event)
    }

    /** Joystick axes, the physical mouse and wheel/touchpad scrolling while a session is frontmost. */
    override fun dispatchGenericMotionEvent(event: MotionEvent): Boolean {
        val viewer = runtime.viewer
        if (viewer != null && !runtime.inPip) {
            if (viewer.gamepadMotionEvent(event)) return true
            // While captured, relative mouse events arrive once through onCapturedPointerEvent.
            // Reading the same motion here as well would double every movement and button press.
            if (!viewer.mouseCaptured) {
                if (viewer.mouseTouchEvent(event)) return true
                if (viewer.mouseGenericEvent(event)) return true
            }
        }
        return super.dispatchGenericMotionEvent(event)
    }

    override fun onStart() {
        super.onStart()
        runtime.inFront = true
        runtime.tellAboutPairing()
        if (!runtime.inPip) runtime.viewer?.resumePlayback()
    }

    /**
     * Leaving for another app pauses locally: surface and sound stop, locks are dropped and held
     * input is released. Picture-in-picture and multi-window changes keep the stream running.
     */
    override fun onStop() {
        runtime.inFront = false
        if (!isChangingConfigurations) runtime.tellAboutPairing()
        if (!runtime.inPip) runtime.viewer?.pausePlayback()
        super.onStop()
    }

    override fun onUserLeaveHint() {
        super.onUserLeaveHint()
        if (runtime.viewer != null && runtime.settings.values.value.pictureInPicture && !runtime.inPip) {
            try {
                enterPictureInPictureMode(PictureInPictureParams.Builder().setAspectRatio(Rational(16, 9)).build())
            } catch (_: Exception) {
                // The device may refuse PiP (for example while a consent dialog is open).
            }
        }
    }

    override fun onPictureInPictureModeChanged(isInPictureInPictureMode: Boolean, newConfig: Configuration) {
        super.onPictureInPictureModeChanged(isInPictureInPictureMode, newConfig)
        runtime.inPip = isInPictureInPictureMode
        runtime.tellAboutPairing()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) runtime.viewer?.shareClip()
    }

    override fun onDestroy() {
        if (isFinishing) runtime.inPip = false
        super.onDestroy()
    }
}
