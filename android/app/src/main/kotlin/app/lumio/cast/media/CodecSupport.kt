package app.lumio.cast.media

import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import app.lumio.core.VideoCodec

val VideoCodec.mime: String
    get() = when (this) {
        VideoCodec.H264 -> MediaFormat.MIMETYPE_VIDEO_AVC
        VideoCodec.HEVC -> MediaFormat.MIMETYPE_VIDEO_HEVC
        VideoCodec.AV1 -> MediaFormat.MIMETYPE_VIDEO_AV1
    }

/** Which codecs of this phone are worth using. */
object CodecSupport {
    private val all by lazy { MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.toList() }

    private fun find(mime: String, encoder: Boolean): List<MediaCodecInfo> = all.filter { info ->
        info.isEncoder == encoder && !info.isAlias && info.supportedTypes.any { it.equals(mime, true) }
    }

    /** Hardware first; within it the ones that promise low latency. Tunnelled and secure variants are left out. */
    fun decoders(codec: VideoCodec): List<MediaCodecInfo> = find(codec.mime, encoder = false)
        .filter { !it.name.endsWith(".secure") && !it.name.contains("tunnel", true) }
        .sortedWith(compareBy({ !it.isHardwareAccelerated }, { !lowLatency(it, codec.mime) }))

    fun encoders(codec: VideoCodec): List<MediaCodecInfo> = find(codec.mime, encoder = true).sortedBy { !it.isHardwareAccelerated }

    fun lowLatency(info: MediaCodecInfo, mime: String): Boolean = Build.VERSION.SDK_INT >= 30 &&
        info.getCapabilitiesForType(mime).isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)

    /** Best first: hardware decoders only, and H.264 in any case because every device has it. */
    val decodable: List<VideoCodec> by lazy {
        listOf(VideoCodec.AV1, VideoCodec.HEVC, VideoCodec.H264).filter { c ->
            c == VideoCodec.H264 || decoders(c).any { it.isHardwareAccelerated }
        }
    }

    /** What this phone can send. AV1 encoders of phones are still too slow for this. */
    val encodable: List<VideoCodec> by lazy {
        listOf(VideoCodec.HEVC, VideoCodec.H264).filter { c -> encoders(c).any { it.isHardwareAccelerated || c == VideoCodec.H264 } }
    }
}
