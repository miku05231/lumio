package app.lumio.cast.media

import android.app.Application
import android.content.Context
import android.media.AudioManager
import androidx.test.core.app.ApplicationProvider
import app.lumio.core.AudioReceiver
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], application = Application::class)
class AudioPlayerFocusTest {
    @Test fun aRefusedAudioFocusRequestStaysSilentAndNeverAbandonsForeignFocus() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val manager = context.getSystemService(AudioManager::class.java)
        val shadow = shadowOf(manager)
        shadow.setNextFocusRequestResponse(AudioManager.AUDIOFOCUS_REQUEST_FAILED)
        val player = AudioPlayer(context)
        player.start(AudioReceiver())
        assertNotNull(shadow.lastAudioFocusRequest)
        player.stop()
        assertNull(shadow.lastAbandonedAudioFocusRequest)

    }
}
