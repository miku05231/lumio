package app.lumio.cast

import app.lumio.cast.service.CastLimits
import org.junit.Assert.assertEquals
import org.junit.Test

class CastLimitsTest {
    private fun size(limit: CastLimits, w: Int, h: Int) = limit.scale(w, h, 1216, 2640).let { (1216 * it).toInt() to (2640 * it).toInt() }

    @Test fun nativeMeansTheScreenItself() = assertEquals(1216 to 2640, size(CastLimits(), 0, 0))

    @Test fun theViewerDecidesWithoutALimit() {
        assertEquals(2560, size(CastLimits(), 2560, 1440).second)
        assertEquals(1216 to 2640, size(CastLimits(), 3840, 2160))
        assertEquals(120, CastLimits().fps(240, 120)); assertEquals(60, CastLimits().fps(60, 120))
    }

    @Test fun thePhoneIsTheUpperLimit() {
        val limit = CastLimits(maxFps = 60, maxShortEdge = 720)
        assertEquals(720, size(limit, 0, 0).first)
        assertEquals(1280, size(limit, 1280, 720).second)
        assertEquals(60, limit.fps(120, 120)); assertEquals(30, limit.fps(30, 120))
    }
}
