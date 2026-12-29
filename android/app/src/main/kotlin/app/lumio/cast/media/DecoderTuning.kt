package app.lumio.cast.media

/** One configure attempt for a decoder: what is added on top of the plain video format. */
internal data class DecoderTuningPlan(
    val platformLowLatency: Boolean,
    val operatingRate: Int?,
    val vendorKeys: List<Pair<String, Int>>,
)

/**
 * Android decoder tuning in three stages. Level 0 asks for everything the platform and the
 * vendor expose, level 1 keeps only Android's own low-latency flag, level 2 is the plain format.
 * A codec that advertises FEATURE_LowLatency gets only the platform flag at every tuned stage.
 */
internal object DecoderTuning {
    private data class VendorKey(val name: String, val value: Int, val makers: List<String>)

    private val vendor = listOf(
        VendorKey("vendor.qti-ext-dec-low-latency.enable", 1, listOf("qti", "qcom")),
        VendorKey("vendor.qti-ext-dec-picture-order.enable", 1, listOf("qti", "qcom")),
        VendorKey("vendor.rtc-ext-dec-low-latency.enable", 1, listOf("exynos")),
        VendorKey("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-req", 1, listOf("hisi")),
        VendorKey("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-rdy", -1, listOf("hisi")),
        VendorKey("vendor.low-latency.enable", 1, listOf("amlogic")),
        VendorKey("vdec-lowlatency", 1, listOf("mtk")),
    )

    /**
     * @param apiLevel Build.VERSION.SDK_INT
     * @param supportedVendorParameters getSupportedVendorParameters() on API 31+, null below it
     */
    fun plan(
        level: Int,
        apiLevel: Int,
        codecName: String,
        officialLowLatency: Boolean,
        fps: Int,
        supportedVendorParameters: Set<String>? = null,
    ): DecoderTuningPlan {
        if (level >= 2) return DecoderTuningPlan(false, null, emptyList())
        val platformFlag = apiLevel >= 30 && !officialLowLatency
        if (officialLowLatency) {
            // The codec already promises low latency; vendor knobs and an extreme operating rate
            // can make those decoders slower or crash, so leave them alone.
            return DecoderTuningPlan(apiLevel >= 30, null, emptyList())
        }
        if (level == 1) return DecoderTuningPlan(platformFlag, null, emptyList())
        val qualcomm = codecName.contains("qti", true) || codecName.contains("qcom", true)
        val rate = if (qualcomm) Short.MAX_VALUE.toInt() else fps.coerceAtLeast(1) * 2
        val keys = if (supportedVendorParameters != null) {
            vendor.filter { it.name in supportedVendorParameters }
        } else {
            vendor.filter { key -> key.makers.any { codecName.contains(it, true) } }
        }
        return DecoderTuningPlan(platformFlag, rate, keys.map { it.name to it.value })
    }
}
