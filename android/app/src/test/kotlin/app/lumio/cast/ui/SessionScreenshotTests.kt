package app.lumio.cast.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onRoot
import app.lumio.cast.ThemeChoice
import app.lumio.core.SessionPhase
import app.lumio.core.ViewerState
import com.github.takahirom.roborazzi.captureRoboImage
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File

@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
abstract class SessionScreenshotTests {
    @get:Rule val compose = createComposeRule()
    abstract val form: String
    abstract val pixels: Pair<Float, Float>

    private fun shot(page: String, theme: String, dark: Boolean, state: ViewerState = PreviewSessionUi.streaming(PreviewData.studio, dark), setup: PreviewSessionUi.() -> Unit = {}) {
        val screens = File(requireNotNull(System.getProperty("lumio.screens")))
        screens.mkdirs()
        val controller = PreviewSessionUi(device = PreviewData.studio, dark = dark, initialState = state, size = pixels)
        controller.setup()
        seedScreens()
        compose.setContent {
            LumioTheme(choice = if (dark) ThemeChoice.DARK else ThemeChoice.LIGHT) {
                Box(Modifier.fillMaxSize().background(LocalLumioColors.current.bg)) {
                    SessionScreen(controller = controller, onExit = {}, stagePreview = { PreviewStage() })
                }
            }
        }
        compose.waitForIdle()
        compose.onRoot().captureRoboImage(File(screens, "$page-$theme-$form.png").absolutePath)
    }

    private fun pairing(dark: Boolean) = ViewerState(
        phase = SessionPhase.PAIRING, deviceName = PreviewData.studio.name, kind = PreviewData.studio.kind,
        fingerprint = PreviewData.studio.fingerprint, pairingCode = "482917",
    )

    @Test fun dockLight() = shot("session-dock", "light", false) { sheetOpen = true }
    @Test fun dockDark() = shot("session-dock", "dark", true) { sheetOpen = true }
    @Test fun gamepadLight() = shot("session-gamepad", "light", false) { padVisible = true }
    @Test fun gamepadDark() = shot("session-gamepad", "dark", true) { padVisible = true; notice = "已连接 · 手柄视角" }
    @Test fun keyboardLight() = shot("session-keyboard", "light", false) { keyboardOpen = true }
    @Test fun qualityDark() = shot("session-quality", "dark", true) { qualityOpen = true }
    @Test fun pairingLight() = shot("session-pairing", "light", false, pairing(false))
    @Test fun pairingDark() = shot("session-pairing", "dark", true, pairing(true))
}

@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi")
class PortraitSessionScreenshotTests : SessionScreenshotTests() {
    override val form = "portrait"
    override val pixels = 822f to 1782f
}

@Config(sdk = [35], qualifiers = "w891dp-h411dp-land-xhdpi")
class LandscapeSessionScreenshotTests : SessionScreenshotTests() {
    override val form = "landscape"
    override val pixels = 1782f to 822f
}

@Config(sdk = [35], qualifiers = "w1024dp-h768dp-land-mdpi")
class TabletSessionScreenshotTests : SessionScreenshotTests() {
    override val form = "tablet"
    override val pixels = 1024f to 768f
}
