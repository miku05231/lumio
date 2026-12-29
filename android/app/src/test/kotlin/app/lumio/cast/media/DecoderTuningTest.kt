package app.lumio.cast.media

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DecoderTuningTest {
    @Test fun aggressiveStageUsesOnlyProbedVendorKeysAndQualcommOperatingRate() {
        val supported = setOf("vendor.qti-ext-dec-low-latency.enable", "vendor.other.unrelated")
        val plan = DecoderTuning.plan(0, 34, "c2.qti.avc.decoder", false, 60, supported)
        assertTrue(plan.platformLowLatency)
        assertEquals(Short.MAX_VALUE.toInt(), plan.operatingRate)
        assertEquals(listOf("vendor.qti-ext-dec-low-latency.enable" to 1), plan.vendorKeys)
    }

    @Test fun advertisedPlatformLowLatencyGetsNoVendorKnobsOrOperatingRate() {
        val supported = setOf("vendor.qti-ext-dec-low-latency.enable", "vendor.qti-ext-dec-picture-order.enable")
        val zero = DecoderTuning.plan(0, 34, "c2.qti.avc.decoder", true, 60, supported)
        assertTrue(zero.platformLowLatency)
        assertNull(zero.operatingRate)
        assertTrue(zero.vendorKeys.isEmpty())
        val one = DecoderTuning.plan(1, 34, "c2.qti.avc.decoder", true, 60, supported)
        assertEquals(zero, one)
    }

    @Test fun fallbackStagesDropKnobsThenThePlatformFlag() {
        val supported = setOf("vendor.qti-ext-dec-low-latency.enable")
        val first = DecoderTuning.plan(1, 33, "c2.qti.avc.decoder", false, 60, supported)
        assertTrue(first.platformLowLatency)
        assertNull(first.operatingRate)
        assertTrue(first.vendorKeys.isEmpty())
        val plain = DecoderTuning.plan(2, 33, "c2.qti.avc.decoder", false, 60, supported)
        assertEquals(DecoderTuningPlan(false, null, emptyList()), plain)
    }

    @Test fun androidElevenUsesMakerNameAndKeepsPlatformFlag() {
        val plan = DecoderTuning.plan(0, 30, "OMX.amlogic.avc.decoder", false, 30, null)
        assertTrue(plan.platformLowLatency)
        assertEquals(60, plan.operatingRate)
        assertEquals(listOf("vendor.low-latency.enable" to 1), plan.vendorKeys)
        assertEquals(emptyList<Pair<String, Int>>(), DecoderTuning.plan(1, 30, "OMX.amlogic.avc.decoder", false, 30, null).vendorKeys)
    }

    @Test fun androidTenHasVendorAndRateStagesWithoutPlatformFlag() {
        val plan = DecoderTuning.plan(0, 29, "c2.exynos.h264.decoder", false, 45, null)
        assertFalse(plan.platformLowLatency)
        assertEquals(90, plan.operatingRate)
        assertEquals(listOf("vendor.rtc-ext-dec-low-latency.enable" to 1), plan.vendorKeys)
        val fallback = DecoderTuning.plan(1, 29, "c2.exynos.h264.decoder", false, 45, null)
        assertEquals(DecoderTuningPlan(false, null, emptyList()), fallback)
    }

    @Test fun probedSetIsAuthoritativeOnAndroidTwelveAndNewer() {
        val plan = DecoderTuning.plan(0, 31, "c2.qti.avc.decoder", false, 60, emptySet())
        assertTrue(plan.platformLowLatency)
        assertEquals(32767, plan.operatingRate)
        assertTrue(plan.vendorKeys.isEmpty())
    }
}
