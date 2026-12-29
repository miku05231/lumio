package app.lumio.cast.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onRoot
import app.lumio.cast.ThemeChoice
import com.github.takahirom.roborazzi.captureRoboImage
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File

/** Accessibility audit at the largest supported font scale, 150 percent. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi", fontScale = 1.5f)
class LargeFontScreenshotTests {
    @get:Rule
    val compose = createComposeRule()

    private fun output(name: String): File {
        val screens = File(requireNotNull(System.getProperty("lumio.screens"))).absoluteFile
        val project = requireNotNull(screens.parentFile?.parentFile?.parentFile) { "unexpected screenshot path" }
        val folder = File(project, ".work/tmp/font150").apply { mkdirs() }
        return File(folder, "font150-$name-portrait.png")
    }

    private fun page(page: String, tab: AppTab) {
        seedScreens()
        compose.setContent { PreviewApp(tab = tab, dark = false) }
        compose.waitForIdle()
        compose.onRoot().captureRoboImage(output(page).absolutePath)
    }

    @Test fun devices() = page("devices", AppTab.DEVICES)
    @Test fun cast() = page("cast", AppTab.CAST)
    @Test fun files() = page("files", AppTab.FILES)
    @Test fun settings() = page("settings", AppTab.SETTINGS)

    @Test fun sessionDock() {
        val controller = PreviewSessionUi(dark = false).apply { sheetOpen = true }
        seedScreens()
        compose.setContent {
            LumioTheme(choice = ThemeChoice.LIGHT) {
                Box(Modifier.fillMaxSize().background(Color.Black)) {
                    SessionScreen(controller = controller, onExit = {}, stagePreview = { PreviewStage() })
                }
            }
        }
        compose.waitForIdle()
        compose.onRoot().captureRoboImage(output("session-dock-light").absolutePath)
    }

    @Test fun sessionKeyboard() {
        val controller = PreviewSessionUi(dark = false).apply { keyboardOpen = true }
        seedScreens()
        compose.setContent {
            LumioTheme(choice = ThemeChoice.LIGHT) {
                Box(Modifier.fillMaxSize().background(Color.Black)) {
                    SessionScreen(controller = controller, onExit = {}, stagePreview = { PreviewStage() })
                }
            }
        }
        compose.waitForIdle()
        compose.onRoot().captureRoboImage(output("session-keyboard-light").absolutePath)
    }
}
