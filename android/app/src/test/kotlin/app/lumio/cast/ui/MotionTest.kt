package app.lumio.cast.ui

import androidx.compose.animation.core.FiniteAnimationSpec
import androidx.compose.animation.core.TargetBasedAnimation
import androidx.compose.animation.core.VectorConverter
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import app.lumio.cast.session.TouchMode
import app.lumio.core.PadButton
import app.lumio.core.SessionPhase
import app.lumio.core.ViewerState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** The budget of the motion: what a touch does is there in its own frame, and what still moves is only a picture of itself. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w411dp-h891dp-port-xhdpi")
class MotionTest {
    @get:Rule val compose = createComposeRule()

    private fun show(reduceMotion: Boolean = false, content: @Composable () -> Unit) {
        seedScreens()
        compose.setContent { LumioTheme(reduceMotion = reduceMotion) { content() } }
        compose.waitForIdle()
    }

    private fun session(state: ViewerState = PreviewSessionUi.streaming(PreviewData.studio, false), leaving: () -> Boolean = { false }, shown: Boolean = true, onExit: () -> Unit = {}): PreviewSessionUi =
        PreviewSessionUi(initialState = state).also { ui ->
            if (!shown) ui.pictureShown = false
            ui.engine.mode = TouchMode.DIRECT
            show { SessionScreen(controller = ui, onExit = onExit, leaving = leaving(), stagePreview = { PreviewStage() }) }
        }

    /** From here on every frame is asked for. */
    private fun frames(n: Int = 1) {
        compose.mainClock.autoAdvance = false
        repeat(n) { compose.waitForIdle(); compose.mainClock.advanceTimeByFrame() }
        compose.waitForIdle()
    }

    private fun tapPicture() = compose.onRoot().performTouchInput { down(Offset(width * 0.6f, height * 0.45f)); up() }

    // ------------------------------------------------------------ the table

    private fun ms(spec: FiniteAnimationSpec<Rect>, from: Rect, to: Rect) = TargetBasedAnimation(spec, Rect.VectorConverter, from, to)

    @Test fun theNumbersOfTheTableAreQuick() {
        val motion = LumioMotion()
        val small = Rect(40f, 300f, 400f, 500f)
        val whole = Rect(0f, 0f, 1216f, 2640f)
        val morph = ms(motion.morph(), small, whole)
        val late = morph.getValueFromNanos(200_000_000)
        assertTrue("a screen has all but arrived after 0.2 s: $late", late.bottom > 2640 - 0.03f * 2140 && late.right > 1216 - 0.03f * 816)
        assertTrue("and rests soon after: ${morph.durationNanos / 1_000_000}", morph.durationNanos < 480_000_000)
        val settle = TargetBasedAnimation(motion.settleOffset(), IntOffset.VectorConverter, IntOffset(0, 84), IntOffset.Zero)
        assertTrue("${settle.durationNanos / 1_000_000}", settle.durationNanos < 200_000_000)
        assertEquals(0f, motion.ease.transform(0f), 0f)
        assertEquals(1f, motion.ease.transform(1f), 0f)
        assertEquals(0.45f, motion.ease.transform(0.1f), 0.01f)
    }

    @Test fun withLessMotionNothingMovesAndFadesAreShort() {
        val motion = LumioMotion(reduceMotion = true)
        assertEquals(0L, ms(motion.morph(), Rect.Zero, Rect(0f, 0f, 1000f, 1000f)).durationNanos)
        assertEquals(0L, TargetBasedAnimation(motion.press(), Float.VectorConverter, 0.97f, 1f).durationNanos)
        for (length in listOf(motion.inMs, motion.outMs, motion.veilMs, motion.wordsMs, motion.rollMs, motion.pictureMs))
            assertTrue(TargetBasedAnimation(motion.fade<Float>(length), Float.VectorConverter, 0f, 1f).durationNanos <= 80_000_000)
    }

    // ------------------------------------------------------------ pages

    @Test fun theBackGestureShowsTheDevicesBelow() {
        var back by mutableStateOf(0f)
        show { PageStack(AppTab.FILES, rememberSaveableStateHolder(), { back }) { page, shown -> if (shown) Text(page.name) } }
        texts("DEVICES").assertCountEquals(0)
        back = 0.5f
        compose.waitForIdle()
        compose.onNodeWithText("DEVICES").assertIsDisplayed()
        compose.onNodeWithText("FILES").assertIsDisplayed()
        back = 0f
        compose.waitForIdle()
        texts("DEVICES").assertCountEquals(0)
    }

    // ------------------------------------------------------------ press

    private fun labelWidth() = compose.onNodeWithText("开始", useUnmergedTree = true).fetchSemanticsNode().boundsInRoot.width

    @Test fun aButtonInAListAnswersInTheFrameOfTheTouch() {
        var clicks = 0
        show { Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState())) { LumioButton("开始", { clicks++ }); Spacer(Modifier.height(2000.dp)) } }
        val whole = labelWidth()
        frames(0)
        compose.onNodeWithText("开始").performTouchInput { down(center) }
        frames()
        assertEquals("pressed in at once, without the 100 ms of a list", whole * 0.97f, labelWidth(), 0.6f)
        compose.onNodeWithText("开始").performTouchInput { up() }
        frames(12)
        assertEquals("and back", whole, labelWidth(), 0.1f)
        assertEquals(1, clicks)
    }

    @Test fun aListThatTakesTheFingerLetsTheButtonGo() {
        var clicks = 0
        show { Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState())) { LumioButton("开始", { clicks++ }); Spacer(Modifier.height(2000.dp)) } }
        val whole = labelWidth()
        compose.onNodeWithText("开始").performTouchInput { down(center); repeat(6) { moveBy(Offset(0f, -12f)) } }
        compose.waitForIdle()
        assertEquals(whole, labelWidth(), 0.1f)
        compose.onRoot().performTouchInput { up() }
        compose.waitForIdle()
        assertEquals(0, clicks)
    }

    @Test fun theWholeRowOfASwitchSwitches() {
        var on by mutableStateOf(false)
        show { SettingSwitchRow("触感反馈", checked = on, onChange = { on = it }) }
        compose.onNodeWithText("触感反馈").performClick()
        compose.waitForIdle()
        assertTrue(on)
    }

    // ------------------------------------------------------------ numbers

    private fun texts(text: String) = compose.onAllNodesWithText(text, useUnmergedTree = true)

    @Test fun aNumberThatChangesFastIsNotRolled() {
        var number by mutableStateOf("41")
        show { RollingNumber(number) }
        compose.mainClock.advanceTimeBy(1000)
        frames(0)
        number = "42"
        frames(2)
        texts("1").assertCountEquals(1)
        texts("2").assertCountEquals(1)
        frames(5)
        number = "43"
        frames()
        texts("2").assertCountEquals(0)
        texts("3").assertCountEquals(1)
        frames(12)
        number = "47"
        frames()
        texts("3").assertCountEquals(0)
    }

    // ------------------------------------------------------------ session

    @Test fun aTapOnThePictureClosesTheSheetAndStaysHere() {
        val ui = session()
        ui.sheetOpen = true
        compose.waitForIdle()
        ui.sent.clear()
        tapPicture()
        compose.waitForIdle()
        assertFalse(ui.sheetOpen)
        assertEquals("the other side hears nothing of it", emptyList<String>(), ui.sent)
        tapPicture()
        compose.waitForIdle()
        assertTrue("the next one is for the other side", ui.sent.isNotEmpty())
    }

    @Test fun aSheetThatLeavesCannotBeHit() {
        var exits = 0
        val ui = session(onExit = { exits++ })
        ui.sheetOpen = true
        compose.waitForIdle()
        val tile = compose.onNodeWithText("断开连接").fetchSemanticsNode().boundsInRoot.center
        ui.sent.clear()
        frames(0)
        ui.sheetOpen = false
        frames(2)
        compose.onNodeWithText("断开连接").assertExists()
        compose.onRoot().performTouchInput { down(tile); up() }
        frames(1)
        assertEquals(0, exits)
        assertTrue("the picture below takes the touch: ${ui.sent}", ui.sent.isNotEmpty())
        frames(8)
        compose.onAllNodesWithText("断开连接").assertCountEquals(0)
    }

    @Test fun aNoticeKeepsItsWordsWhileItLeaves() {
        val ui = session()
        ui.notice = "电脑的剪贴板已复制"
        compose.waitForIdle()
        compose.onNodeWithText("电脑的剪贴板已复制").assertExists()
        frames(0)
        ui.notice = null
        frames(3)
        compose.onNodeWithText("电脑的剪贴板已复制").assertExists()
        frames(8)
        compose.onAllNodesWithText("电脑的剪贴板已复制").assertCountEquals(0)
    }

    @Test fun theWordsStayUntilAPictureHasReallyBeenShown() {
        val ui = session(shown = false)
        compose.mainClock.advanceTimeBy(LumioMotion().patienceMs + 100)
        compose.waitForIdle()
        compose.onNodeWithText("正在接收第一帧…").assertExists()
        ui.sent.clear()
        tapPicture()
        compose.waitForIdle()
        assertTrue("the stream runs, so touches are for the other side", ui.sent.isNotEmpty())
        frames(0)
        ui.pictureShown = true
        frames(3)
        compose.onNodeWithText("正在接收第一帧…").assertExists()
        frames(8)
        compose.onAllNodesWithText("正在接收第一帧…").assertCountEquals(0)
    }

    @Test fun anotherSizeOfThePictureIsCoveredOnlyWhenItTakesLong() {
        val ui = session()
        frames(2)
        ui.pictureShown = false
        frames(12)
        texts("正在接收第一帧…").assertCountEquals(0)
        ui.pictureShown = true
        frames(4)
        ui.pictureShown = false
        frames(1)
        compose.mainClock.advanceTimeBy(LumioMotion().changeMs + 200)
        frames(2)
        texts("正在接收第一帧…").assertCountEquals(1)
        ui.pictureShown = true
        frames(12)
        texts("正在接收第一帧…").assertCountEquals(0)
    }

    @Test fun cancelIsDeafUntilItCanBeSeen() {
        var exits = 0
        val ui = PreviewSessionUi(initialState = ViewerState(phase = SessionPhase.PAIRING, pairingCode = "482917", deviceName = "工作室电脑"))
        seedScreens()
        compose.mainClock.autoAdvance = false
        compose.setContent { LumioTheme { SessionScreen(controller = ui, onExit = { exits++ }, stagePreview = { PreviewStage() }) } }
        frames()
        val cancel = compose.onNodeWithText("取消").fetchSemanticsNode().boundsInRoot.center
        fun tap() = compose.onRoot().performTouchInput { down(cancel); up() }
        tap()
        assertEquals("the second half of a double tap", 0, exits)
        frames(6)
        tap()
        assertEquals(1, exits)
    }

    @Test fun theWayHomeHasNoWords() {
        var leaving by mutableStateOf(false)
        val ui = session(leaving = { leaving })
        frames(0)
        leaving = true
        ui.stateFlow.value = ui.stateFlow.value.copy(phase = SessionPhase.ENDED)
        frames(2)
        compose.onAllNodesWithText("连接已断开").assertCountEquals(0)
        compose.onAllNodesWithText("返回设备").assertCountEquals(0)
    }

    @Test fun aPadThatIsPutAwayLetsGoAtOnce() {
        val ui = session()
        ui.padVisible = true
        compose.waitForIdle()
        val a = ui.padLayout.controls.first { it.label == "A" }
        compose.onRoot().performTouchInput { down(Offset(width * a.x, height * a.y)) }
        compose.waitForIdle()
        assertEquals(PadButton.A, ui.pad.buttons)
        frames(0)
        ui.padVisible = false
        frames(1)
        assertEquals("held no longer, though it still fades", 0, ui.pad.buttons)
        compose.onRoot().performTouchInput { moveBy(Offset(4f, 4f)) }
        frames(1)
        assertEquals(0, ui.pad.buttons)
        compose.onRoot().performTouchInput { up() }
        frames(12)
        // And it works again when it comes back.
        ui.padVisible = true
        frames(12)
        compose.onRoot().performTouchInput { down(Offset(width * a.x, height * a.y)) }
        frames(1)
        assertEquals(PadButton.A, ui.pad.buttons)
        compose.onRoot().performTouchInput { up() }
        frames(6)
        assertEquals(0, ui.pad.buttons)
    }

    @Test fun theHandleTakesTheNearerEdge() {
        val ui = session()
        val mark = { compose.onNodeWithContentDescription("流光标志").fetchSemanticsNode().boundsInRoot.center }
        val width = compose.onRoot().fetchSemanticsNode().boundsInRoot.width
        val from = mark()
        assertTrue("$from", from.x < width * 0.15f)
        compose.onRoot().performTouchInput { down(from); repeat(10) { moveBy(Offset(width * 0.06f, 20f)) } }
        compose.waitForIdle()
        val held = mark()
        assertTrue("it follows the finger: $held", held.x > width * 0.55f && held.x < width * 0.8f)
        frames(0)
        compose.onRoot().performTouchInput { up() }
        frames(3)
        assertTrue("on its way, not there in one jump: ${mark()}", mark().x in held.x..width * 0.93f)
        frames(16)
        assertTrue("${mark()}", mark().x > width * 0.9f)
        assertFalse(ui.sheetOpen)
    }

    @Test fun aQuestionClosesWithItsContentAndIsGone() {
        var open by mutableStateOf(true)
        show { LumioDialog(open, { open = false }) { LumioButton("完成", { open = false }) } }
        compose.onNodeWithText("完成").assertExists()
        frames(0)
        open = false
        frames(2)
        compose.onNodeWithText("完成").assertExists()
        frames(8)
        compose.onAllNodesWithText("完成").assertCountEquals(0)
        open = true
        frames(3)
        compose.onNode(hasText("完成") and hasClickAction()).assertExists()
    }

    @Test fun withLessMotionAPressMovesNothing() {
        show(reduceMotion = true) { LumioButton("开始", {}) }
        val whole = labelWidth()
        compose.onNodeWithText("开始").performTouchInput { down(center) }
        compose.waitForIdle()
        assertEquals(whole, labelWidth(), 0f)
        compose.onNodeWithText("开始").performTouchInput { up() }
    }
}
