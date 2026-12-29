package app.lumio.cast

import android.app.Application
import android.app.NotificationManager
import android.content.ClipDescription
import android.content.Context
import android.os.PersistableBundle
import androidx.test.core.app.ApplicationProvider
import app.lumio.cast.media.SoundGate
import app.lumio.cast.service.NotificationHelper
import app.lumio.cast.ui.padAlpha
import app.lumio.core.AudioReceiver
import app.lumio.core.AudioSink
import app.lumio.core.FileProgress
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], application = Application::class)
class SessionRulesTest {
    private class Player : AudioSink {
        var playing = false
        var starts = 0
        override val deviceMs = 20.0
        override fun start(source: AudioReceiver) { playing = true; starts++ }
        override fun stop() { playing = false }
    }

    @Test fun mutedOrHiddenSoundGivesThePlayerBack() {
        val player = Player()
        val gate = SoundGate(player, on = false)
        gate.start(AudioReceiver())
        assertFalse("a silent session never takes the focus", player.playing)
        gate.on = true
        assertTrue(player.playing)
        gate.on = false
        assertFalse(player.playing)
        gate.on = true
        gate.paused = true
        assertFalse(player.playing)
        // The session connects again while the app is out of sight.
        gate.stop()
        gate.start(AudioReceiver())
        assertFalse(player.playing)
        gate.paused = false
        assertTrue(player.playing)
        assertEquals(3, player.starts)
        gate.stop()
        assertFalse(player.playing)
    }

    @Test fun ownAndSecretCopiesStayOnThePhone() {
        fun about(label: String, secret: Boolean = false) = ClipDescription(label, arrayOf("text/plain")).apply {
            if (secret) extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) }
        }
        assertTrue(ClipRule.maySend(about("note")))
        assertFalse(ClipRule.maySend(about("流光")))
        assertFalse(ClipRule.maySend(about("流光图片")))
        assertFalse(ClipRule.maySend(about("note", secret = true)))
        assertFalse(ClipRule.isNew(about("note"), System.currentTimeMillis()))
    }

    @Test fun theSliderChangesTheControlsAndKeepsTheOldLook() {
        assertEquals(0.86f, padAlpha(0.6f), 0.001f)
        assertEquals(1f, padAlpha(1f), 0.001f)
        assertTrue(padAlpha(0.15f) in 0.1f..0.3f)
    }

    @Test fun everyFileHasItsNotificationAndTabsDoNotMix() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        NotificationHelper.ensureChannels(context)
        val shadow = shadowOf(context.getSystemService(NotificationManager::class.java))
        val file = FileProgress("a", "a.zip", 5, 10, incoming = true, finished = false, peer = "书房电脑")
        NotificationHelper.showTransfer(context, file)
        NotificationHelper.showTransfer(context, file.copy(key = "b", name = "b.zip"))
        assertEquals(2, shadow.size())
        NotificationHelper.showTransfer(context, file.copy(done = 10, finished = true))
        assertEquals(2, shadow.size())
        val cast = NotificationHelper.castNotification(context, "正在投屏")
        val done = NotificationHelper.transferFinished(context, file)
        val castTab = shadowOf(cast.contentIntent).savedIntent.getStringExtra(NotificationHelper.EXTRA_TAB)
        val fileTab = shadowOf(done.contentIntent).savedIntent.getStringExtra(NotificationHelper.EXTRA_TAB)
        assertEquals("cast", castTab)
        assertNotEquals(castTab, fileTab)
        NotificationHelper.cancelTransfer(context, "a")
        assertEquals(1, shadow.size())
    }
}
