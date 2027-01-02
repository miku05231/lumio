package app.lumio.cast.ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.longClick
import androidx.compose.ui.test.onAllNodesWithContentDescription
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import app.lumio.core.RemoteDevice
import com.github.takahirom.roborazzi.captureRoboImage
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** Presses the real controls: what they do, not how they look. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi")
class SessionBehaviourTest {
    @get:Rule val compose = createComposeRule()

    private fun show(content: @Composable () -> Unit) {
        seedScreens()
        compose.setContent { LumioTheme { content() } }
        compose.waitForIdle()
    }

    private fun session(watching: Boolean = false, setup: PreviewSessionUi.() -> Unit): PreviewSessionUi {
        val state = PreviewSessionUi.streaming(PreviewData.studio, false).copy(watching = watching, controlling = !watching)
        return PreviewSessionUi(initialState = state).apply(setup).also { ui ->
            show { SessionScreen(controller = ui, onExit = {}, stagePreview = { PreviewStage() }) }
        }
    }

    @Test fun aControlFollowsTheFingerWhileTheLayoutIsEdited() {
        val ui = session { padVisible = true; padEditing = true }
        for (before in ui.padLayout.controls.filter { it.label == "A" || it.label == "R" || it.label == "Y" }) {
            var from = Offset.Zero
            compose.onRoot().performTouchInput {
                from = Offset(width * before.x, height * before.y)
                down(from)
                repeat(12) { moveBy(Offset(-12f, -14f)) }
                up()
            }
            compose.waitForIdle()
            val after = ui.padLayout.controls.first { it.id == before.id }
            assertTrue("moved from ${before.x},${before.y} to ${after.x},${after.y}", after.x < before.x - 0.05f && after.y < before.y - 0.02f)
            assertFalse("dragging opens no panel", ui.layoutPanelOpen)
            assertEquals(before.id, ui.editingPadId)
        }
    }

    @Test fun theEditorLooksLikeThis() {
        session { padVisible = true; padEditing = true }
        compose.onRoot().captureRoboImage(File(System.getProperty("lumio.screens")!!, "session-gamepad-edit-light-portrait.png").absolutePath)
    }

    @Config(sdk = [35], qualifiers = "w891dp-h411dp-land-xhdpi")
    @Test fun theEditorLooksLikeThisInLandscape() {
        session { padVisible = true; padEditing = true }
        compose.onRoot().captureRoboImage(File(System.getProperty("lumio.screens")!!, "session-gamepad-edit-light-landscape.png").absolutePath)
    }

    @Test fun aTapWithoutMovingPressesDpadAndTriggers() {
        val ui = session { padVisible = true }
        fun hold(at: androidx.compose.ui.test.TouchInjectionScope.() -> Offset) {
            compose.onRoot().performTouchInput { down(at()) }
            compose.waitForIdle()
        }
        fun release() { compose.onRoot().performTouchInput { up() }; compose.waitForIdle() }
        val pad = ui.padLayout.controls.first { it.kind == app.lumio.cast.session.ControlKind.DPAD }
        hold { Offset(width * pad.x, height * pad.y - 40.dp.toPx()) }
        assertEquals(app.lumio.core.PadButton.UP, ui.pad.buttons)
        release()
        assertEquals("a game must get to see the shortest tap", app.lumio.core.PadButton.UP, ui.pad.buttons)
        compose.mainClock.advanceTimeBy(60)
        assertEquals(0, ui.pad.buttons)
        val trigger = ui.padLayout.controls.first { it.label == "LT" }
        hold { Offset(width * trigger.x, height * trigger.y) }
        assertTrue("${ui.pad.lt}", ui.pad.lt > 240)
        release()
        assertTrue("${ui.pad.lt}", ui.pad.lt > 240)
        compose.mainClock.advanceTimeBy(60)
        assertEquals(0, ui.pad.lt)
    }

    @Test fun aStickPushedUpSaysUp() {
        val ui = session { padVisible = true }
        val stick = ui.padLayout.controls.first { it.label == "L" }
        compose.onRoot().performTouchInput {
            down(Offset(width * stick.x, height * stick.y))
            moveBy(Offset(0f, -60f))
        }
        compose.waitForIdle()
        assertTrue("up is positive: ${ui.pad}", ui.pad.ly > 10_000 && kotlin.math.abs(ui.pad.lx) < 3_000)
        compose.onRoot().performTouchInput { up() }
        compose.waitForIdle()
        assertEquals(0, ui.pad.ly)
    }

    @Test fun whatIsOpenedFromTheSheetIsNotCoveredByIt() {
        val ui = session { sheetOpen = true }
        compose.onNodeWithText("游戏手柄").performClick()
        assertTrue(ui.padVisible)
        assertFalse(ui.sheetOpen)
    }

    @Test fun aWatcherIsNotOfferedTheRate() {
        session(watching = true) { qualityOpen = true }
        compose.onAllNodesWithText("码率上限").assertCountEquals(0)
        compose.onNodeWithText("你在观看，码率和帧率由控制的人决定。").assertExists()
    }

    @Test fun theOneInControlIs() {
        val ui = session { qualityOpen = true }
        compose.onNodeWithText("8 Mbps").performClick()
        assertEquals(8000, ui.bitrateNow)
        assertEquals("the settings stay as they are", 0, ui.preferences.bitrateKbps)
    }

    @Test fun aPhoneThatShowsNothingYetCanBeAsked() {
        val phone = PreviewData.guest.copy(online = true, trusted = true, acceptsSessions = false)
        val closed = PreviewData.laptop.copy(acceptsSessions = false)
        val asked = ArrayList<RemoteDevice>()
        show { DevicesScreen(devices = listOf(phone, closed), onConnect = { asked += it }) }
        compose.onNodeWithText("在线，连接时要对方同意", substring = true, useUnmergedTree = true).assertExists()
        compose.onNodeWithText(closed.name, substring = true).performClick()
        compose.onNodeWithText(phone.name, substring = true).performClick()
        assertEquals(listOf(phone), asked)
    }

    @Test fun onlyADeviceThatCanWakeReactsWhileItSleeps() {
        val asleep = PreviewData.laptop.copy(online = false)
        val gone = PreviewData.tablet.copy(online = false)
        val asked = ArrayList<RemoteDevice>()
        show { DevicesScreen(devices = listOf(asleep, gone), onConnect = { asked += it }, canWake = { it.id == asleep.id }) }
        compose.onNodeWithText("离线，点一下唤醒并连接", substring = true, useUnmergedTree = true).assertExists()
        compose.onNodeWithText(gone.name, substring = true).performClick()
        compose.onNodeWithText(asleep.name, substring = true).performClick()
        assertEquals(listOf(asleep), asked)
    }

    @Test fun aKnownDeviceCanBeForgottenAlsoWhileItSleeps() {
        val gone = PreviewData.laptop.copy(online = false, trusted = true)
        val stranger = PreviewData.tablet.copy(online = true, trusted = false)
        val (asked, forgotten) = ArrayList<RemoteDevice>() to ArrayList<RemoteDevice>()
        show { DevicesScreen(devices = listOf(gone, stranger), onConnect = { asked += it }, canWake = { true }, onForget = { forgotten += it }) }
        compose.onAllNodesWithContentDescription("忘记${stranger.name}").assertCountEquals(0)
        compose.onNodeWithContentDescription("忘记${gone.name}").performClick()
        compose.onNodeWithText("忘记${gone.name}？").assertExists()
        compose.onNodeWithText("取消").performClick()
        compose.waitForIdle()
        compose.onAllNodesWithText("忘记${gone.name}？").assertCountEquals(0)
        assertEquals(emptyList<RemoteDevice>(), forgotten)
        // A long press leads to the same question.
        compose.onNodeWithText(gone.name, substring = true).performTouchInput { longClick() }
        compose.onNodeWithText("忘记").performClick()
        compose.waitForIdle()
        assertEquals(listOf(gone), forgotten)
        assertEquals("none of this connects", emptyList<RemoteDevice>(), asked)
    }
}
