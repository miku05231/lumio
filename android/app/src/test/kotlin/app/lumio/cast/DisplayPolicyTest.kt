package app.lumio.cast

import org.junit.Assert.assertEquals
import org.junit.Test

class DisplayPolicyTest {
    @Test fun followOtherRequestsTheHostNativeSize() {
        assertEquals(0 to 0, DisplayPolicy.requestSize(1080, 2400, -1))
    }

    @Test fun followThisScreenRequestsItsOwnPixels() {
        assertEquals(1080 to 2400, DisplayPolicy.requestSize(1080, 2400, 0))
        assertEquals(2400 to 1080, DisplayPolicy.requestSize(2400, 1080, 0))
    }

    @Test fun positiveResolutionCapsTheLongestSideWithoutUpscaling() {
        assertEquals(324 to 720, DisplayPolicy.requestSize(1080, 2400, 720))
        assertEquals(1080 to 486, DisplayPolicy.requestSize(2400, 1080, 1080))
        assertEquals(1080 to 2400, DisplayPolicy.requestSize(1080, 2400, 4320))
        assertEquals(720 to 405, DisplayPolicy.requestSize(1280, 720, 720))
    }

    @Test fun requestedFpsNeverExceedsTheWholeFramePanelRate() {
        assertEquals(120, DisplayPolicy.frameRate(120f, 120))
        assertEquals(120, DisplayPolicy.frameRate(120f, 240))
        assertEquals(59, DisplayPolicy.frameRate(59.94f, 60))
        assertEquals(48, DisplayPolicy.frameRate(59.94f, 48))
        assertEquals(60, DisplayPolicy.frameRate(90f, 60))
    }

    @Test fun unknownRefreshAndOutOfRangeValuesUseSafeBounds() {
        assertEquals(59, DisplayPolicy.panelFps(59.94f))
        assertEquals(60, DisplayPolicy.panelFps(null))
        assertEquals(60, DisplayPolicy.panelFps(Float.NaN))
        assertEquals(10, DisplayPolicy.frameRate(null, 2))
        assertEquals(240, DisplayPolicy.frameRate(360f, 500))
        assertEquals(240, DisplayPolicy.panelFps(360f))
    }
}
