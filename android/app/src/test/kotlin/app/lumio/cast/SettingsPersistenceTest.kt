package app.lumio.cast

import app.lumio.cast.session.OverlayLayout
import app.lumio.cast.session.TouchMode
import app.lumio.core.VideoCodec
import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SettingsPersistenceTest {
    @Test
    fun everySettingSurvivesJsonRoundTrip() {
        val original = AppSettings(
            deviceName = "客厅平板", theme = ThemeChoice.DARK, reduceMotion = true, haptics = false,
            fps = 90, bitrateKbps = 12_000, resolution = 1440, codec = VideoCodec.H264,
            fill = true, smooth = true, showStats = true, playAudio = false, pointerSpeed = 1.3f,
            naturalScroll = false, pictureInPicture = false, wakeOnConnect = false,
            castAudio = false, castFps = 30, castSize = 1440, allowControl = true,
            allowClipboard = false, allowFiles = false, castHintSeen = true,
        )

        assertEquals(original, AppSettings.of(original.toJson()))
    }

    @Test
    fun unknownOrOutOfRangeValuesAreNormalised() {
        val parsed = AppSettings.of(
            mapOf(
                "fps" to 999, "pointerSpeed" to 9.0, "theme" to "neon", "codec" to "vp9",
                "castMaxFps" to 3, "bitrateKbps" to -4, "castMaxSize" to 720,
            ),
        )

        assertEquals(240, parsed.fps)
        assertEquals(3f, parsed.pointerSpeed, 0f)
        assertEquals(ThemeChoice.SYSTEM, parsed.theme)
        assertNull(parsed.codec)
        assertEquals(10, parsed.castFps)
        assertEquals(0, parsed.bitrateKbps)
        assertEquals(720, parsed.castSize)
    }

    @Test
    fun settingsAndPerDeviceLayoutsAreWrittenAndReadBack() {
        val folder = Files.createTempDirectory("lumio-settings-test").toFile()
        try {
            val file = File(folder, "lumio/settings.json")
            val first = SettingsStore(file)
            first.update { it.copy(deviceName = "书房的小平板", allowControl = true, castSize = 1440) }
            val customPad = OverlayLayout.gamepad.copy(opacity = 0.5f)
                .with(OverlayLayout.gamepad.controls.first().copy(x = 0.2f, scale = 1.4f))
            first.updateDevice("fingerprint-a") {
                it.copy(mode = TouchMode.DIRECT, pad = customPad, keys = OverlayLayout.keys, showKeys = true)
            }
            assertTrue("settings writer did not finish", waitForContent(file, "fingerprint-a"))

            val second = SettingsStore(file)
            assertEquals("书房的小平板", second.values.value.deviceName)
            assertTrue(second.values.value.allowControl)
            assertEquals(1440, second.values.value.castSize)
            val prefs = second.device("fingerprint-a")
            assertEquals(TouchMode.DIRECT, prefs.mode)
            assertEquals(customPad, prefs.pad)
            assertEquals(OverlayLayout.keys, prefs.keys)
            assertTrue(prefs.showKeys)
            assertEquals(TouchMode.TRACKPAD, second.device("fingerprint-b").mode)
        } finally {
            folder.deleteRecursively()
        }
    }

    @Test
    fun blankFingerprintNeverCreatesADeviceEntry() {
        val folder = Files.createTempDirectory("lumio-settings-blank").toFile()
        try {
            val store = SettingsStore(File(folder, "settings.json"))
            store.updateDevice("") { it.copy(mode = TouchMode.MOUSE) }
            assertEquals(TouchMode.TRACKPAD, store.device("").mode)
        } finally {
            folder.deleteRecursively()
        }
    }

    private fun waitForContent(file: File, marker: String): Boolean {
        val deadline = System.currentTimeMillis() + 3_000
        while (System.currentTimeMillis() < deadline) {
            try {
                if (file.isFile && file.length() > 0 && file.readText().contains(marker)) return true
            } catch (_: java.io.IOException) {
                // Atomic replacement briefly closes the handle on Windows; check again.
            }
            Thread.sleep(15)
        }
        return false
    }
}
