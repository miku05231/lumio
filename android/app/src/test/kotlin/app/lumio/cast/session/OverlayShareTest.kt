package app.lumio.cast.session

import app.lumio.core.PadButton
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class OverlayShareTest {
    @Test
    fun shareIsVersionedCompactAndRoundTripsTheDefaults() {
        val text = OverlayLayout.gamepad.share()
        assertTrue(text.startsWith("lumio-layout:2:{"))
        assertFalse(text.contains("\n"))
        assertTrue(text.length < 1_000)
        assertEquals(OverlayLayout.gamepad, OverlayLayout.parse(text))
        assertEquals(OverlayLayout.keys, OverlayLayout.parse(OverlayLayout.keys.share()))
    }

    @Test
    fun combinedKeysAndMacrosSurviveTheRoundTrip() {
        val layout = OverlayLayout(
            listOf(
                OverlayControl(
                    7, ControlKind.MACRO, "连招", 0.3f, 0.4f, 0.9f,
                    macro = listOf(
                        MacroStep(MacroAction.TAP, 'A'.code),
                        MacroStep(MacroAction.PAUSE, ms = 180),
                        MacroStep(MacroAction.DOWN, Vk.CTRL),
                        MacroStep(MacroAction.TAP, 'C'.code),
                        MacroStep(MacroAction.UP, Vk.CTRL),
                    ),
                ),
                OverlayControl(9, ControlKind.KEYS, "复制", 0.94f, 0.46f, keys = listOf(Vk.CTRL, 'C'.code)),
                OverlayControl(11, ControlKind.PAD_BUTTON, "A", 0.8f, 0.7f, 1.1f, button = PadButton.A),
            ),
            0.35f,
        )
        val text = layout.share()
        assertTrue(text.length < 600)
        assertEquals(layout, OverlayLayout.parse(text))
        assertTrue(OverlayLayout.validMacro(layout.controls.first().macro))
        assertEquals(35 + 180 + 35, OverlayLayout.macroDurationMs(layout.controls.first().macro))
    }

    @Test
    fun shareImportRefusesOldVersionsExtraFieldsAndNonCanonicalText() {
        val text = OverlayLayout.gamepad.share()
        assertNull(OverlayLayout.parse(""))
        assertNull(OverlayLayout.parse("not a layout"))
        assertNull(OverlayLayout.parse(text.replace("lumio-layout:2:", "lumio-layout:")))
        assertNull(OverlayLayout.parse(text.replace("lumio-layout:2:", "lumio-layout:3:")))
        assertEquals(OverlayLayout.gamepad, OverlayLayout.parse(" \n$text \n"))
        assertNull(OverlayLayout.parse(text + "x"))
        assertNull(OverlayLayout.parse(text.replaceFirst("\"o\":60", "\"o\":60,\"x\":1")))
        assertNull(OverlayLayout.parse(text.replaceFirst("\"o\":60", "\"o\":60,\"o\":60")))
        assertNull(OverlayLayout.parse(text.replaceFirst("\"o\":60", "\"o\":101")))
        assertNull(OverlayLayout.parse(text.replaceFirst("[1,0,\"L\"", "[1,99,\"L\"")))
    }

    @Test
    fun shareImportRefusesInvalidControlsAndMacros() {
        // Keep the fixtures below stable while the default left-stick position evolves.
        val text = OverlayLayout.gamepad.share().replace("130,615", "130,640")
        assertNull(OverlayLayout.parse(text.replace("[1,0,\"L\",130,640", "[0,0,\"L\",130,640")))
        assertNull(OverlayLayout.parse(text.replace("[2,2,\"\",400,800", "[1,2,\"\",400,800")))
        assertNull(OverlayLayout.parse(text.replace("[1,0,\"L\",130,640", "[1,0,\"L\",1001,640")))
        assertNull(OverlayLayout.parse(text.replace("[4,3,\"Y\",870,450,90,32768", "[4,3,\"Y\",870,450,49,32768")))
        assertNull(OverlayLayout.parse(text.replace("[8,4,\"LT\",70,100,100,0", "[8,4,\"LT\",70,100,100,4096")))
        val layout = OverlayLayout(
            listOf(OverlayControl(1, ControlKind.MACRO, "连招", 0.5f, 0.5f, macro = listOf(MacroStep(MacroAction.TAP, 'A'.code)))),
        )
        val shared = layout.share()
        assertNull(OverlayLayout.parse(shared.replace("[3,65]", "[3,-1]")))
        assertNull(OverlayLayout.parse(shared.replace("[3,65]", "[3,4096]")))
        assertFalse(OverlayLayout.validMacro(emptyList()))
        assertFalse(OverlayLayout.validMacro(listOf(MacroStep(MacroAction.PAUSE, ms = 10))))
        assertFalse(OverlayLayout.validMacro(listOf(MacroStep(MacroAction.TAP, 'A'.code), MacroStep(MacroAction.PAUSE, ms = 10_000))))
    }

    @Test
    fun defaultGamepadHasNoOverlappingControlsOnSupportedAspects() {
        val sizes = listOf(
            // 16:9
            320f to 568f, 568f to 320f, 360f to 640f, 640f to 360f, 411f to 731f, 731f to 411f,
            // 20:9
            320f to 711f, 711f to 320f, 360f to 800f, 800f to 360f, 411f to 914f, 914f to 411f,
            // 4:3, both orientations
            320f to 427f, 427f to 320f, 480f to 640f, 640f to 480f, 360f to 480f, 480f to 360f,
            600f to 800f, 800f to 600f, 1024f to 768f, 768f to 1024f,
            // Roomier tablets
            1200f to 1600f, 1280f to 800f, 960f to 720f, 1280f to 720f,
            // Height threshold between compact and regular overlays.
            320f to 520f, 320f to 521f, 891f to 411f, 600f to 960f,
        )
        assertEquals(15, OverlayLayout.gamepad.controls.size)
        for ((width, height) in sizes) {
            // GamepadOverlay receives the stage after the compact top/leading gutters.
            val areaWidth = if (height < 520f) width - 62f else width
            val areaHeight = if (height < 520f) height - 74f else height
            val placements = padPlacements(OverlayLayout.gamepad, areaWidth, areaHeight)
            assertEquals("all controls drawn on ${width}x$height", 15, placements.size)
            for (p in placements) {
                assertTrue("${p.control.label} stays on screen on ${width}x$height", p.left >= 4f && p.top >= 4f && p.right <= areaWidth - 4f + 0.01f && p.bottom <= areaHeight - 4f + 0.01f)
            }
            for (i in placements.indices) for (j in i + 1 until placements.size) {
                val a = placements[i]
                val b = placements[j]
                assertFalse(
                    "${a.control.label} overlaps ${b.control.label} on ${width}x$height",
                    a.overlaps(b),
                )
            }
        }
    }
}
