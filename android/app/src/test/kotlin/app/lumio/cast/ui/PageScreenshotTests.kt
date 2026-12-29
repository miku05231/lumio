package app.lumio.cast.ui

import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onRoot
import com.github.takahirom.roborazzi.captureRoboImage
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File

/** Renders the shipped pages on the JVM with Robolectric native graphics and Roborazzi. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
abstract class PageScreenshotTests {
    @get:Rule
    val compose = createComposeRule()

    abstract val form: String

    private fun shot(page: String, theme: String, tab: AppTab, dark: Boolean) {
        val screens = File(requireNotNull(System.getProperty("lumio.screens")) { "lumio.screens is not configured" })
        screens.mkdirs()
        seedScreens()
        compose.setContent { PreviewApp(tab = tab, dark = dark) }
        compose.waitForIdle()
        compose.onRoot().captureRoboImage(File(screens, "$page-$theme-$form.png").absolutePath)
    }

    @Test fun devicesLight() = shot("devices", "light", AppTab.DEVICES, false)
    @Test fun devicesDark() = shot("devices", "dark", AppTab.DEVICES, true)
    @Test fun castLight() = shot("cast", "light", AppTab.CAST, false)
    @Test fun castDark() = shot("cast", "dark", AppTab.CAST, true)
    @Test fun filesLight() = shot("files", "light", AppTab.FILES, false)
    @Test fun filesDark() = shot("files", "dark", AppTab.FILES, true)
    @Test fun settingsLight() = shot("settings", "light", AppTab.SETTINGS, false)
    @Test fun settingsDark() = shot("settings", "dark", AppTab.SETTINGS, true)
}

@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi")
class PortraitPageScreenshotTests : PageScreenshotTests() {
    override val form: String = "portrait"
}

@Config(sdk = [35], qualifiers = "w891dp-h411dp-land-xhdpi")
class LandscapePageScreenshotTests : PageScreenshotTests() {
    override val form: String = "landscape"
}

@Config(sdk = [35], qualifiers = "w1024dp-h768dp-land-mdpi")
class TabletPageScreenshotTests : PageScreenshotTests() {
    override val form: String = "tablet"
}
