package app.lumio.cast

import app.lumio.cast.media.VideoDecoder
import app.lumio.cast.media.needsNewCodec
import app.lumio.core.VideoCodec
import app.lumio.core.VideoFormat
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/** What covers the stage leaves with the word of the decoder alone: on a fast phone the state of the session comes after the first picture. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class FirstPictureTest {
    private val format = VideoFormat(VideoCodec.HEVC, 1176, 662, 60, 27_000)

    @Test fun onlyAStreamThatNeedsANewCodecCoversTheStage() {
        fun new(next: VideoFormat, running: Boolean = true, old: VideoFormat? = format) = needsNewCodec(running, old, next)
        assertFalse("another bitrate must not hide the picture", new(format.copy(bitrateKbps = 9_000)))
        assertFalse(new(format.copy(fps = 30)))
        assertFalse("nor a connection that comes back", new(format))
        assertTrue(new(format.copy(width = 1280, height = 720)))
        assertTrue(new(format.copy(codec = VideoCodec.H264)))
        assertTrue("the app was away meanwhile, its new surface is empty", new(format, running = false))
        assertTrue(new(format, running = false, old = null))
    }

    @Test fun theStageIsSaidToBeEmptyBeforeTheFirstPicture() {
        val said = ArrayList<Boolean>()
        val decoder = VideoDecoder({ said += it }, {})
        decoder.configure(format)
        assertEquals(listOf(false), said)
        decoder.release()
    }
}
