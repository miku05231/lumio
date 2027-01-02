package app.lumio.cast.ui

import app.lumio.cast.ScreenStore
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsNotDisplayed
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isSelectable
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.performTouchInput
import androidx.test.core.app.ApplicationProvider
import app.lumio.cast.LumioApplication
import app.lumio.core.DeviceKind
import app.lumio.core.KnownDevice
import app.lumio.core.RemoteDevice
import java.net.InetAddress
import java.net.ServerSocket
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** The whole app with its real runtime: pages, the way into a session and the way home. The other side is a port that never answers. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi")
class RootMotionTest {
    @get:Rule val compose = createComposeRule()
    private val runtime get() = ApplicationProvider.getApplicationContext<LumioApplication>().runtime
    private val silent = ServerSocket(0, 50, InetAddress.getLoopbackAddress())

    @Before fun fill() {
        // Real devices in the network of the tester would move the list.
        runtime.node.stopDiscovery()
        for (i in 1..12) {
            val fp = "%02x".format(i * 17).repeat(32)
            runtime.node.trust.put(KnownDevice(fp, "电脑 %02d".format(i), null, DeviceKind.PC, "Windows 11", "127.0.0.1", silent.localPort, null, 0))
        }
        runtime.node.publishDevices()
        compose.setContent { LumioRoot(runtime) }
        compose.waitForIdle()
    }

    @After fun close() {
        runtime.endViewer()
        silent.close()
    }

    private fun tab(name: String) = compose.onNode(isSelectable() and hasText(name))
    private fun frames(n: Int = 1) {
        compose.mainClock.autoAdvance = false
        repeat(n) { compose.waitForIdle(); compose.mainClock.advanceTimeByFrame() }
        compose.waitForIdle()
    }
    private fun device(n: Int): RemoteDevice = runtime.node.devices.value.first { it.name == "电脑 %02d".format(n) }

    @Test fun aPageIsThereInTheFrameOfTheTapAndKeepsItsPlace() {
        frames(0)
        tab("设置").performClick()
        frames()
        compose.onNodeWithText("这台设备").assertIsDisplayed()
        compose.onNode(hasText("电脑 01") and hasClickAction()).assertIsNotDisplayed()
        frames(8)
        compose.mainClock.autoAdvance = true
        compose.onNodeWithText("检查更新").performScrollTo()
        compose.waitForIdle()
        frames(0)
        val place = compose.onNodeWithText("检查更新").fetchSemanticsNode().boundsInRoot
        tab("设备").performClick()
        frames()
        compose.onNode(hasText("电脑 01") and hasClickAction()).assertIsDisplayed()
        frames(8)
        tab("设置").performClick()
        frames()
        compose.onNodeWithText("检查更新").assertIsDisplayed()
        frames(8)
        assertEquals(place, compose.onNodeWithText("检查更新").fetchSemanticsNode().boundsInRoot)
    }

    @Test fun whatLiesBelowANewPageTakesNoTouch() {
        frames(0)
        tab("投屏").performClick()
        frames()
        // The device list stays composed, but nothing of it may answer.
        compose.onRoot().performTouchInput { down(Offset(width * 0.5f, height * 0.9f)); up() }
        frames(2)
        assertNull(runtime.viewer)
    }

    @Test fun theListIsWhereItWasAfterASession() {
        compose.onNode(hasScrollAction()).performScrollToNode(hasText("电脑 09"))
        compose.waitForIdle()
        val place = compose.onNode(hasText("电脑 09") and hasClickAction()).fetchSemanticsNode().boundsInRoot
        frames(0)
        runtime.connect(device(9))
        frames()
        assertNotNull(runtime.viewer)
        compose.onNodeWithText("正在连接电脑 09").assertExists()
        frames(40)
        runtime.endViewer()
        frames()
        compose.onNode(hasText("电脑 09") and hasClickAction()).assertExists()
        frames(60)
        assertEquals(place, compose.onNode(hasText("电脑 09") and hasClickAction()).fetchSemanticsNode().boundsInRoot)
    }

    @Test fun aFingerThatRestsOnAPageThatWentPressesNothing() {
        frames(0)
        val card = compose.onNode(hasText("电脑 01") and hasClickAction()).fetchSemanticsNode().boundsInRoot.center
        compose.onRoot().performTouchInput { down(card) }
        frames(3)
        runtime.requestedTab.value = "settings"
        frames(12)
        compose.onNodeWithText("这台设备").assertIsDisplayed()
        compose.onRoot().performTouchInput { up() }
        frames(3)
        assertNull(runtime.viewer)
    }

    @Test fun aChoiceDoesNotStayOpenOverAnotherPage() {
        tab("设置").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("目标帧率").performScrollTo().performClick()
        compose.waitForIdle()
        compose.onNodeWithText("30 fps").assertIsDisplayed()
        runtime.requestedTab.value = "files"
        compose.waitForIdle()
        compose.onNodeWithText("30 fps").assertDoesNotExist()
        tab("设置").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("30 fps").assertDoesNotExist()
    }

    @Test fun theLastPictureGrowsWithoutWordsUntilItTakesLonger() {
        ScreenStore.put(device(3).fingerprint, android.graphics.Bitmap.createBitmap(64, 36, android.graphics.Bitmap.Config.ARGB_8888))
        frames(0)
        runtime.connect(device(3))
        frames(20)
        compose.onNodeWithText("正在连接电脑 03").assertDoesNotExist()
        frames(30)
        compose.onNodeWithText("正在连接电脑 03").assertIsDisplayed()
        compose.onNodeWithText("取消").assertIsDisplayed()
    }

    @Test fun aNewSessionCanBeginWhileTheLastOneGoesHome() {
        frames(0)
        repeat(4) {
            runtime.connect(device(1))
            val first = runtime.viewer
            frames(4)
            runtime.endViewer()
            assertNull("free at once", runtime.viewer)
            frames(3)
            runtime.connect(device(1 + it % 2))
            assertNotNull(runtime.viewer)
            assert(runtime.viewer !== first)
            frames(5)
            runtime.endViewer()
            frames(2)
        }
        frames(60)
        compose.onNode(hasText("电脑 01") and hasClickAction()).assertIsDisplayed()
    }

    @Test fun aSessionCanBeginFromAnotherPage() {
        tab("文件").performClick()
        compose.waitForIdle()
        frames(0)
        runtime.connect(device(2))
        frames(40)
        compose.onNodeWithText("正在连接电脑 02").assertIsDisplayed()
        runtime.endViewer()
        frames(60)
        compose.onNodeWithText("选择文件发送").assertIsDisplayed()
    }
}
