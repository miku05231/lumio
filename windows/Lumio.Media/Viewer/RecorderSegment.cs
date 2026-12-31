using System.Buffers;
using System.Runtime.InteropServices;
using Concentus;
using FFmpeg.AutoGen;
using Lumio.Core;

namespace Lumio.Media;

internal readonly record struct SegmentResult(string Path, long StartTick, long EndTick, long Bytes, bool HasMedia, int VideoPackets, int AudioPackets);

/// <summary>One fragmented MP4 of a recording: video is copied as received, Opus packets are decoded and encoded to AAC.</summary>
internal sealed unsafe class RecorderSegment : IDisposable
{
    public const int VideoTimescale = 90000;
    public const int AudioTimescale = 48000;
    private const int AacFrameSamples = 1024;
    private const int AacEncoderDelay = 1024;
    private const int OpusFrameSamples = 480;
    private const int RestartNumbers = 200;   // a step back this large is a new session, not a late packet
    private const int LostNumbers = 50;       // up to here lost packets are counted, beyond only the time counts
    private const long GapSamples = 4800;     // 100 ms
    private const int DriftWindow = 200;      // packets
    private const int ReorderWindow = 4;
    // The size of a fragment header is filled in afterwards, which only works while the header is still in the 32 KB
    // buffer. Many packets at once, after a slow moment of the disk or for a long silence, must not make it larger.
    private const int FragmentPackets = 500;

    private readonly VideoFormat _format;
    private readonly string _path;
    private readonly long _startTick;
    private readonly long _nominalVideoTicks;
    private readonly long _tenMsTicks;
    private readonly RecorderIo _io;

    private AVFormatContext* _fmt;
    private AVStream* _videoStream;
    private AVStream* _audioStream;
    private AVCodecContext* _aac;
    private AVFrame* _aacFrame;
    private AVPacket* _heldVideo;
    private AVPacket* _buildVideo;
    private AVPacket* _heldAudio;
    private AVPacket* _buildAudio;
    private bool _heldVideoValid;
    private bool _heldAudioValid;
    private bool _wrotePacket;
    private bool _disposed;

    private byte[] _videoScratch = new byte[64 * 1024];
    private int _videoPackets;
    private int _audioPackets;
    private long _clockTick;
    private long _fragmentAnchorTick;
    private int _packetsSinceFlush;
    private int _flushedFragments;

    private IOpusDecoder? _opusDecoder;
    private readonly Dictionary<uint, (byte[] Data, int Length, long Ticks)> _audioPending = new();
    private bool _audioStarted;
    private bool _audioPlaced;
    private uint _audioNextSeq;
    private long _audioNewestTick = long.MinValue;
    private long _audioSamples;               // where the next sample goes, counted from the first picture
    private long _audioCut;                   // samples from before the first picture, still to be dropped
    private long _quietSamples;               // silence since the last sound
    private long _driftLeast = long.MaxValue;
    private int _driftCount;
    private long _slew;                       // samples still to be added or taken away, a few in each packet
    private long _lastWrittenAudioPts = long.MinValue;
    private readonly float[] _pcm = new float[4096 * 2];
    private readonly float[] _decodeScratch = new float[OpusFrameSamples * 2];
    private readonly float[] _stretched = new float[(OpusFrameSamples + 8) * 2];
    private int _pcmFrames;
    private long _pcmBaseSample;
    private readonly long[] _aacPtsRing = new long[256];
    private int _aacPtsHead;
    private int _aacPtsCount;

    private long _lastVideoPts = long.MinValue;
    private long _lastVideoTick = long.MinValue;

    private long _fragmentTicks;

    public string FilePath => _path;
    public long BytesWritten => _io.BytesWritten;
    public bool WrotePacket => _wrotePacket;
    public int FlushedFragments => _flushedFragments;
    public int AudioPackets => _audioPackets;

    public RecorderSegment(string path, VideoFormat format, long startTick, byte[] videoExtradata, Stream stream)
    {
        _path = path;
        _format = format;
        _startTick = startTick;
        _clockTick = startTick;
        _fragmentAnchorTick = Clock.Now;
        _nominalVideoTicks = Math.Max(1, format.Fps > 0 ? (long)Math.Round(Clock.Frequency / (double)format.Fps) : (long)Math.Round(Clock.Frequency * 0.033));
        _tenMsTicks = (long)Math.Round(Clock.Frequency * 0.01);
        _fragmentTicks = (long)Math.Round(Clock.Frequency * 0.25);
        _io = new RecorderIo(stream, read: false, write: true, seek: false);
        try
        {
            Open(videoExtradata);
        }
        catch
        {
            Cleanup();
            _disposed = true;
            throw;
        }
    }

    private void Open(byte[] videoExtradata)
    {
        _fmt = ffmpeg.avformat_alloc_context();
        if (_fmt == null) throw new OutOfMemoryException("avformat_alloc_context");
        var output = ffmpeg.av_guess_format("mp4", null, null);
        if (output == null) throw new FfmpegException(ffmpeg.AVERROR(ffmpeg.EINVAL), "mp4 muxer");
        _fmt->oformat = output;
        _fmt->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        _fmt->pb = _io.Attach();

        _videoStream = ffmpeg.avformat_new_stream(_fmt, null);
        _audioStream = ffmpeg.avformat_new_stream(_fmt, null);
        if (_videoStream == null || _audioStream == null) throw new OutOfMemoryException("avformat_new_stream");
        _videoStream->time_base = new AVRational { num = 1, den = VideoTimescale };
        _videoStream->avg_frame_rate = new AVRational { num = Math.Max(1, _format.Fps), den = 1 };
        _videoStream->r_frame_rate = _videoStream->avg_frame_rate;
        var vp = _videoStream->codecpar;
        vp->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
        vp->codec_id = _format.Codec switch
        {
            VideoCodec.H264 => AVCodecID.AV_CODEC_ID_H264,
            VideoCodec.Hevc => AVCodecID.AV_CODEC_ID_HEVC,
            VideoCodec.Av1 => AVCodecID.AV_CODEC_ID_AV1,
            _ => throw new NotSupportedException("video codec")
        };
        vp->codec_tag = _format.Codec switch
        {
            VideoCodec.H264 => (uint)RecorderNative.Tag('a', 'v', 'c', '1'),
            VideoCodec.Hevc => (uint)RecorderNative.Tag('h', 'v', 'c', '1'),
            _ => (uint)RecorderNative.Tag('a', 'v', '0', '1')
        };
        vp->width = _format.Width;
        vp->height = _format.Height;
        vp->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        vp->bit_rate = (long)Math.Max(0, _format.BitrateKbps) * 1000;
        vp->extradata = (byte*)ffmpeg.av_mallocz((ulong)(videoExtradata.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
        if (vp->extradata == null) throw new OutOfMemoryException("video extradata");
        Marshal.Copy(videoExtradata, 0, (IntPtr)vp->extradata, videoExtradata.Length);
        vp->extradata_size = videoExtradata.Length;

        _audioStream->time_base = new AVRational { num = 1, den = AudioTimescale };
        var ap = _audioStream->codecpar;
        ap->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
        ap->codec_id = AVCodecID.AV_CODEC_ID_AAC;
        ap->sample_rate = AudioTimescale;
        ffmpeg.av_channel_layout_default(&ap->ch_layout, 2);
        ap->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        ap->frame_size = AacFrameSamples;
        ap->bit_rate = 160000;

        var codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec == null) throw new FfmpegException(ffmpeg.AVERROR(ffmpeg.EINVAL), "aac encoder");
        _aac = ffmpeg.avcodec_alloc_context3(codec);
        if (_aac == null) throw new OutOfMemoryException("aac context");
        _aac->sample_rate = AudioTimescale;
        ffmpeg.av_channel_layout_default(&_aac->ch_layout, 2);
        _aac->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _aac->bit_rate = 160000;
        _aac->time_base = new AVRational { num = 1, den = AudioTimescale };
        _aac->profile = 1; // FF_PROFILE_AAC_LOW
        _aac->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        var result = ffmpeg.avcodec_open2(_aac, codec, null);
        Ffmpeg.Check(result, "open aac encoder");
        Ffmpeg.Check(ffmpeg.avcodec_parameters_from_context(ap, _aac), "aac parameters");
        ap->codec_tag = (uint)RecorderNative.Tag('m', 'p', '4', 'a');
        ap->initial_padding = AacEncoderDelay;
        ap->trailing_padding = 0;
        ap->frame_size = AacFrameSamples;
        ap->sample_rate = AudioTimescale;
        _audioStream->time_base = new AVRational { num = 1, den = AudioTimescale };

        _aacFrame = ffmpeg.av_frame_alloc();
        if (_aacFrame == null) throw new OutOfMemoryException("aac frame");
        _aacFrame->nb_samples = AacFrameSamples;
        _aacFrame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _aacFrame->sample_rate = AudioTimescale;
        _aacFrame->pts = 0;
        ffmpeg.av_channel_layout_default(&_aacFrame->ch_layout, 2);
        Ffmpeg.Check(ffmpeg.av_frame_get_buffer(_aacFrame, 0), "aac frame buffer");

        _heldVideo = AllocPacket();
        _buildVideo = AllocPacket();
        _heldAudio = AllocPacket();
        _buildAudio = AllocPacket();

        _opusDecoder = OpusCodecFactory.CreateDecoder(AudioTimescale, 2);

        AVDictionary* opts = null;
        ffmpeg.av_dict_set(&opts, "movflags", "+frag_custom+empty_moov+default_base_moof", 0);
        ffmpeg.av_dict_set(&opts, "use_editlist", "1", 0);
        result = ffmpeg.avformat_write_header(_fmt, &opts);
        if (opts != null) ffmpeg.av_dict_free(&opts);
        Ffmpeg.Check(result, "write mp4 header");
        ffmpeg.avio_flush(_fmt->pb);
        CheckIo("header");
        _io.FlushToDisk();
    }

    private static AVPacket* AllocPacket()
    {
        var p = ffmpeg.av_packet_alloc();
        return p != null ? p : throw new OutOfMemoryException("av_packet_alloc");
    }

    private void CheckIo(string what)
    {
        if (_fmt != null && _fmt->pb != null && _fmt->pb->error < 0) throw new FfmpegException(_fmt->pb->error, what);
        if (_io.Failure != null) throw new IOException(_io.Error, _io.Failure);
    }

    private long VideoPts(long ticks)
    {
        var raw = (long)Math.Round((ticks - _startTick) * (double)VideoTimescale / Clock.Frequency);
        if (raw < 0) raw = 0;
        if (raw <= _lastVideoPts) raw = _lastVideoPts + 1;
        return raw;
    }

    public void AddVideo(ReadOnlySpan<byte> frame, bool key, long ticks)
    {
        if (ticks > _clockTick) _clockTick = ticks;
        long pts;
        if (_format.Codec == VideoCodec.Av1)
        {
            pts = VideoPts(ticks);
            _lastVideoPts = pts;
            _lastVideoTick = ticks;
            SubmitVideo(pts, key, frame);
            _videoPackets++;
            FollowVideo(ticks);
            return;
        }

        var length = RecorderFormat.ConvertAccessUnit(_format.Codec, frame, ref _videoScratch);
        if (length == 0) return;
        pts = VideoPts(ticks);
        _lastVideoPts = pts;
        _lastVideoTick = ticks;
        SubmitVideo(pts, key, _videoScratch.AsSpan(0, length));
        _videoPackets++;
        FollowVideo(ticks);
    }

    private void SubmitVideo(long pts, bool key, ReadOnlySpan<byte> payload)
    {
        if (_heldVideoValid)
        {
            var duration = pts - _heldVideo->pts;
            if (duration <= 0) duration = 1;
            _heldVideo->duration = duration;
            WritePacket(_heldVideo);
            _heldVideoValid = false;
            ffmpeg.av_packet_unref(_heldVideo);
        }

        Ffmpeg.Check(ffmpeg.av_new_packet(_buildVideo, payload.Length), "video packet");
        if (payload.Length > 0) payload.CopyTo(new Span<byte>(_buildVideo->data, payload.Length));
        _buildVideo->pts = pts;
        _buildVideo->dts = pts;
        _buildVideo->duration = 0;
        _buildVideo->stream_index = _videoStream->index;
        _buildVideo->flags = key ? ffmpeg.AV_PKT_FLAG_KEY : 0;
        ffmpeg.av_packet_unref(_heldVideo);
        ffmpeg.av_packet_move_ref(_heldVideo, _buildVideo);
        _heldVideoValid = true;
    }

    private void WritePacket(AVPacket* packet)
    {
        var r = ffmpeg.av_write_frame(_fmt, packet);
        if (r < 0) throw new FfmpegException(r, $"write packet stream={packet->stream_index} pts={packet->pts} dts={packet->dts} dur={packet->duration} size={packet->size} flag={packet->flags}");
        CheckIo("write packet");
        _wrotePacket = true;
        _packetsSinceFlush++;
        // Fragments are put on disk on wall-clock time, the same clock that a crash or power cut follows.
        // Media ticks may be synthetic or far ahead of real time; flushing by them would only burn fsyncs.
        if (Clock.Now - _fragmentAnchorTick >= _fragmentTicks) FlushFragment();
        else if (_packetsSinceFlush >= FragmentPackets) FlushFragment(toDisk: false);
    }

    private void FlushFragment(bool toDisk = true)
    {
        if (_packetsSinceFlush == 0) return;
        var r = ffmpeg.av_write_frame(_fmt, null);
        if (r < 0) throw new FfmpegException(r, "flush fragment");
        ffmpeg.avio_flush(_fmt->pb);
        CheckIo("flush fragment");
        _packetsSinceFlush = 0;
        _flushedFragments++;
        if (!toDisk) return;
        _io.FlushToDisk();
        _fragmentAnchorTick = Clock.Now;
    }

    // Sound is placed by the time it arrived, counted from the first picture, and the track has no holes: AAC frames
    // follow each other without a gap, because many players only count samples. The clock of the other device's sound
    // card is never quite ours. An hour at 200 ppm is 0.7 s, so the position is compared with the arrival all the time
    // and corrected by a sample here and there. A packet can arrive late but never early: the least delay counts.
    public void AddAudio(uint sequence, ReadOnlySpan<byte> opus, long ticks)
    {
        if (opus.IsEmpty || opus.Length > AudioFormat.MaxPacket) return;
        if (ticks > _clockTick) _clockTick = ticks;
        if (!_audioStarted)
        {
            _audioStarted = true;
            _audioNextSeq = sequence;
        }

        var ahead = unchecked((int)(sequence - _audioNextSeq));
        if (ahead < 0)
        {
            if (ahead > -RestartNumbers && ticks - _audioNewestTick < _tenMsTicks * 50) return; // late, its place is taken
            PumpAudio(force: true); // a new session counts from the beginning again
            _audioNextSeq = sequence;
        }

        if (_audioPending.ContainsKey(sequence)) return;
        if (ticks > _audioNewestTick) _audioNewestTick = ticks;
        var buffer = ArrayPool<byte>.Shared.Rent(opus.Length);
        opus.CopyTo(buffer);
        _audioPending[sequence] = (buffer, opus.Length, ticks);
        PumpAudio(force: false);
    }

    /// <summary>The sample at which a packet that arrived at this tick begins.</summary>
    private long SampleAt(long ticks) =>
        (long)Math.Round((ticks - _tenMsTicks - _startTick) * (double)AudioTimescale / Clock.Frequency);

    /// <summary>The least delay of the waiting packets against the place they would get now.</summary>
    private long LeastError(out long oldestTick)
    {
        var least = long.MaxValue;
        oldestTick = long.MaxValue;
        foreach (var (number, packet) in _audioPending)
        {
            var ahead = unchecked((int)(number - _audioNextSeq));
            var error = SampleAt(packet.Ticks) - _audioSamples - (long)ahead * OpusFrameSamples;
            if (error < least) least = error;
            if (packet.Ticks < oldestTick) oldestTick = packet.Ticks;
        }

        return least;
    }

    private void PumpAudio(bool force)
    {
        if (_audioPending.Count == 0) return;
        if (!_audioPlaced)
        {
            // One second of packets tells where the sound begins, whatever delay the first one had.
            var least = LeastError(out var oldest);
            if (!force && _audioNewestTick - oldest < _tenMsTicks * 100) return;
            _audioPlaced = true;
            if (least > 0) AppendSilence(least);
            else _audioCut = -least;
        }

        while (_audioPending.Count > 0)
        {
            if (!_audioPending.TryGetValue(_audioNextSeq, out var packet))
            {
                int nearest = int.MaxValue, farthest = 0;
                foreach (var number in _audioPending.Keys)
                {
                    var ahead = unchecked((int)(number - _audioNextSeq));
                    nearest = Math.Min(nearest, ahead);
                    farthest = Math.Max(farthest, ahead);
                }

                if (!force && farthest < ReorderWindow) return;
                if (nearest <= LostNumbers) AppendSilence((long)nearest * OpusFrameSamples);
                _audioNextSeq = unchecked(_audioNextSeq + (uint)nearest);
                continue;
            }

            var error = _audioCut > 0 ? 0 : SampleAt(packet.Ticks) - _audioSamples;
            if (error > GapSamples)
            {
                // Either there was no sound for a while (muted, connected again), or the network held packets back and
                // now delivers them all at once. 300 ms later the difference is clear.
                if (!force && _audioNewestTick - packet.Ticks < _tenMsTicks * 30) return;
                var least = LeastError(out _);
                if (least > GapSamples)
                {
                    AppendSilence(least);
                    ResetDrift();
                    error = SampleAt(packet.Ticks) - _audioSamples;
                }
            }

            _audioPending.Remove(_audioNextSeq);
            _audioNextSeq++;
            DecodeOpus(packet.Data.AsSpan(0, packet.Length), drop: error < -GapSamples);
            ArrayPool<byte>.Shared.Return(packet.Data);
            WatchDrift(error);
        }
    }

    /// <summary>Without sound for some seconds the track goes on with silence, so sound and picture stay side by side in the file.</summary>
    private void FollowVideo(long ticks)
    {
        const long far = 3L * AudioTimescale;
        if (!_audioPlaced || SampleAt(ticks) - _audioSamples <= far) return;
        PumpAudio(force: true);
        var behind = SampleAt(ticks) - _audioSamples;
        if (behind <= far) return;
        AppendSilence(behind - 2L * AudioTimescale);
        ResetDrift();
    }

    private void ResetDrift()
    {
        _driftLeast = long.MaxValue;
        _driftCount = 0;
        _slew = 0;
    }

    private void WatchDrift(long error)
    {
        if (_slew != 0) return; // measure again when the last correction is done
        if (error < _driftLeast) _driftLeast = error;
        if (++_driftCount < DriftWindow) return;
        var least = _driftLeast;
        ResetDrift();
        if (Math.Abs(least) >= AudioTimescale / 1000) _slew = least;
    }

    private void DecodeOpus(ReadOnlySpan<byte> opus, bool drop)
    {
        int samples;
        try
        {
            samples = _opusDecoder!.Decode(opus, _decodeScratch.AsSpan(), OpusFrameSamples, false);
        }
        catch (Exception)
        {
            samples = 0;
        }

        if (drop) return;
        if (samples <= 0)
        {
            AppendSilence(OpusFrameSamples);
            return;
        }

        var sound = _decodeScratch.AsSpan(0, samples * 2);
        if (_audioCut > 0)
        {
            var skip = (int)Math.Min(_audioCut, samples);
            _audioCut -= skip;
            AppendSound(sound[(skip * 2)..]);
            return;
        }

        if (_slew != 0 && samples == OpusFrameSamples)
        {
            var most = Math.Abs(_slew) > AudioTimescale / 50 ? 4 : 1;
            var step = (int)Math.Clamp(_slew, -most, most);
            _slew -= step;
            sound = Stretch(sound, samples + step);
        }

        AppendSound(sound);
    }

    private Span<float> Stretch(ReadOnlySpan<float> sound, int count)
    {
        var from = sound.Length / 2;
        var scale = (from - 1.0) / (count - 1);
        for (var i = 0; i < count; i++)
        {
            var at = i * scale;
            var a = Math.Min((int)at, from - 2);
            var part = (float)(at - a);
            _stretched[2 * i] = sound[2 * a] + (sound[2 * a + 2] - sound[2 * a]) * part;
            _stretched[2 * i + 1] = sound[2 * a + 1] + (sound[2 * a + 3] - sound[2 * a + 1]) * part;
        }

        return _stretched.AsSpan(0, count * 2);
    }

    private void AppendSound(ReadOnlySpan<float> sound)
    {
        if (sound.IsEmpty) return;
        sound.CopyTo(_pcm.AsSpan(_pcmFrames * 2));
        _pcmFrames += sound.Length / 2;
        _audioSamples += sound.Length / 2;
        _quietSamples = 0;
        EmitAacFrames();
    }

    private void AppendSilence(long samples)
    {
        if (_audioCut > 0)
        {
            var skip = Math.Min(_audioCut, samples);
            _audioCut -= skip;
            samples -= skip;
        }

        while (samples > 0)
        {
            // After some silent frames the encoder gives the same packet again and again. Hours of silence are written
            // by repeating it, encoding them would keep the pictures waiting.
            if (_quietSamples >= 10 * AacFrameSamples && samples >= 2 * AacFrameSamples && _heldAudioValid)
            {
                var frames = samples / AacFrameSamples;
                RepeatSilence(frames);
                samples -= frames * AacFrameSamples;
                continue;
            }

            var count = (int)Math.Min(samples, AacFrameSamples);
            _pcm.AsSpan(_pcmFrames * 2, count * 2).Clear();
            _pcmFrames += count;
            _audioSamples += count;
            _quietSamples += count;
            samples -= count;
            EmitAacFrames();
        }
    }

    private void RepeatSilence(long frames)
    {
        for (var i = 0L; i < frames; i++)
        {
            Ffmpeg.Check(ffmpeg.av_packet_ref(_buildAudio, _heldAudio), "repeat silence");
            _lastWrittenAudioPts += AacFrameSamples;
            _buildAudio->pts = _lastWrittenAudioPts;
            _buildAudio->dts = _lastWrittenAudioPts;
            SubmitAudioPacket();
        }

        var samples = frames * AacFrameSamples;
        for (var i = 0; i < _aacPtsCount; i++) _aacPtsRing[(_aacPtsHead + i) % _aacPtsRing.Length] += samples;
        _pcmBaseSample += samples;
        _audioSamples += samples;
        _quietSamples += samples;
    }

    private void EmitAacFrames()
    {
        while (_pcmFrames >= AacFrameSamples)
        {
            var pts = _pcmBaseSample;
            FillAacFrame(AacFrameSamples);
            SendAacFrame(pts);
            ConsumePcm(AacFrameSamples);
        }
    }

    private void EmitFinalAacFrame()
    {
        if (_pcmFrames <= 0) return;
        var pts = _pcmBaseSample;
        var have = _pcmFrames;
        FillAacFrame(have);
        SendAacFrame(pts);
        _pcmFrames = 0;
    }

    private void FillAacFrame(int have)
    {
        Ffmpeg.Check(ffmpeg.av_frame_make_writable(_aacFrame), "aac frame writable");
        var left = (float*)_aacFrame->data[0];
        var right = (float*)_aacFrame->data[1];
        var frames = Math.Min(have, AacFrameSamples);
        for (var i = 0; i < frames; i++)
        {
            left[i] = _pcm[2 * i];
            right[i] = _pcm[2 * i + 1];
        }

        for (var i = frames; i < AacFrameSamples; i++) (left[i], right[i]) = (0f, 0f);
    }

    private void ConsumePcm(int frames)
    {
        var remaining = _pcmFrames - frames;
        if (remaining > 0) Array.Copy(_pcm, frames * 2, _pcm, 0, remaining * 2);
        _pcmFrames = remaining;
        _pcmBaseSample += frames;
    }

    private void SendAacFrame(long pts)
    {
        _aacFrame->pts = pts;
        _aacFrame->nb_samples = AacFrameSamples;
        if (_aacPtsCount < _aacPtsRing.Length)
        {
            _aacPtsRing[(_aacPtsHead + _aacPtsCount) % _aacPtsRing.Length] = pts;
            _aacPtsCount++;
        }

        int r;
        while ((r = ffmpeg.avcodec_send_frame(_aac, _aacFrame)) == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            ReceiveAacPackets();
        if (r < 0 && r != ffmpeg.AVERROR_EOF) throw new FfmpegException(r, "send aac frame");
        ReceiveAacPackets();
    }

    private void ReceiveAacPackets()
    {
        while (true)
        {
            ffmpeg.av_packet_unref(_buildAudio);
            var r = ffmpeg.avcodec_receive_packet(_aac, _buildAudio);
            if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN) || r == ffmpeg.AVERROR_EOF) return;
            if (r < 0) throw new FfmpegException(r, "receive aac packet");
            long pts;
            if (_aacPtsCount > 0)
            {
                pts = _aacPtsRing[_aacPtsHead];
                _aacPtsHead = (_aacPtsHead + 1) % _aacPtsRing.Length;
                _aacPtsCount--;
            }
            else
            {
                // The encoder flushed a delayed packet without a matching input timestamp: continue the cadence.
                pts = _lastWrittenAudioPts == long.MinValue ? _buildAudio->pts : _lastWrittenAudioPts + AacFrameSamples;
            }

            if (pts <= _lastWrittenAudioPts) pts = _lastWrittenAudioPts + 1;
            _lastWrittenAudioPts = pts;
            _buildAudio->pts = pts;
            _buildAudio->dts = pts;
            SubmitAudioPacket();
        }
    }

    private void SubmitAudioPacket()
    {
        if (_heldAudioValid)
        {
            var duration = _buildAudio->pts - _heldAudio->pts;
            if (duration <= 0) duration = AacFrameSamples;
            _heldAudio->duration = duration;
            WritePacket(_heldAudio);
            _heldAudioValid = false;
            ffmpeg.av_packet_unref(_heldAudio);
        }

        _buildAudio->stream_index = _audioStream->index;
        _buildAudio->dts = _buildAudio->pts;
        ffmpeg.av_packet_move_ref(_heldAudio, _buildAudio);
        _heldAudioValid = true;
        _audioPackets++;
    }

    private void FlushAacEncoder()
    {
        if (!_audioStarted) return;
        int r;
        while ((r = ffmpeg.avcodec_send_frame(_aac, null)) == ffmpeg.AVERROR(ffmpeg.EAGAIN)) ReceiveAacPackets();
        if (r < 0 && r != ffmpeg.AVERROR_EOF) throw new FfmpegException(r, "flush aac encoder");
        ReceiveAacPackets();
    }

    public SegmentResult Finish(long endTick)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RecorderSegment));
        if (endTick > _clockTick) _clockTick = endTick;
        var videoEndTick = endTick;
        long bytes = 0;
        var wrote = false;
        int videoPackets = 0, audioPackets = 0;
        try
        {
            if (_audioStarted)
            {
                PumpAudio(force: true);
                if (_pcmFrames > 0) EmitFinalAacFrame();
                FlushAacEncoder();
                if (_heldAudioValid)
                {
                    _heldAudio->duration = AacFrameSamples;
                    WritePacket(_heldAudio);
                    _heldAudioValid = false;
                    ffmpeg.av_packet_unref(_heldAudio);
                }
            }

            if (_audioPlaced)
            {
                var soundEnd = _startTick + (long)Math.Round(_audioSamples * (double)Clock.Frequency / AudioTimescale);
                if (soundEnd > videoEndTick) videoEndTick = soundEnd;
            }

            if (_lastVideoTick != long.MinValue && _lastVideoTick + _nominalVideoTicks > videoEndTick) videoEndTick = _lastVideoTick + _nominalVideoTicks;

            if (_heldVideoValid)
            {
                var endPts = (long)Math.Round((videoEndTick - _startTick) * (double)VideoTimescale / Clock.Frequency);
                if (endPts < 0) endPts = 0;
                var duration = endPts - _heldVideo->pts;
                if (duration <= 0) duration = 1;
                _heldVideo->duration = duration;
                WritePacket(_heldVideo);
                _heldVideoValid = false;
                ffmpeg.av_packet_unref(_heldVideo);
            }

            FlushFragment();
            var r = ffmpeg.av_write_trailer(_fmt);
            if (r < 0) throw new FfmpegException(r, "write mp4 trailer");
            ffmpeg.avio_flush(_fmt->pb);
            CheckIo("trailer");
            _io.FlushToDisk();
            bytes = _io.BytesWritten;
            wrote = _wrotePacket;
            videoPackets = _videoPackets;
            audioPackets = _audioPackets;
        }
        finally
        {
            Cleanup();
        }

        return new SegmentResult(_path, _startTick, videoEndTick, bytes, wrote, videoPackets, audioPackets);
    }

    public const string LeftoverPattern = "*.mp4.remux.tmp";

    /// <summary>Makes an ordinary MP4 with the index in front out of a finished fragmented one. If that fails the
    /// fragmented file stays, it can be played as well. Reads and writes the whole file, so never on the writer thread.</summary>
    public static bool TryRemux(string path, long freeBytes)
    {
        var temp = path + ".remux.tmp";
        try
        {
            var size = new FileInfo(ExtendedPath(path)).Length;
            if (freeBytes < size + SessionRecorder.MinFreeBytes)
            {
                MediaLog.Debug("recorder: not enough space for a second copy, kept the fragmented file");
                return false;
            }
        }
        catch (Exception ex)
        {
            MediaLog.Debug("recorder: nothing to rewrite: " + ex.Message);
            return false;
        }

        try
        {
            if (RemuxTo(path, temp))
            {
                File.Move(ExtendedPath(temp), ExtendedPath(path), overwrite: true);
                return true;
            }
        }
        catch (Exception ex)
        {
            MediaLog.Debug("recorder: remux kept fragmented file: " + ex.Message);
        }

        try
        {
            File.Delete(ExtendedPath(temp));
        }
        catch (Exception)
        {
        }

        return false;
    }

    private static AVFormatContext* OpenInput(string path, out RecorderIo io)
    {
        RecorderNative.Load();
        var stream = new FileStream(ExtendedPath(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        io = new RecorderIo(stream, read: true, write: false, seek: true);
        var input = ffmpeg.avformat_alloc_context();
        if (input == null)
        {
            io.Dispose();
            throw new OutOfMemoryException("avformat_alloc_context");
        }

        input->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        try
        {
            input->pb = io.Attach();
        }
        catch
        {
            ffmpeg.avformat_free_context(input);
            io.Dispose();
            throw;
        }

        var r = ffmpeg.avformat_open_input(&input, null, null, null);
        if (r < 0)
        {
            io.Dispose();
            throw new FfmpegException(r, "open recorded file");
        }

        r = ffmpeg.avformat_find_stream_info(input, null);
        if (r < 0)
        {
            ffmpeg.avformat_close_input(&input);
            io.Dispose();
            throw new FfmpegException(r, "read recorded file");
        }

        return input;
    }

    private static void CloseInput(ref AVFormatContext* input, ref RecorderIo? io)
    {
        if (input != null)
        {
            var i = input;
            input = null;
            ffmpeg.avformat_close_input(&i);
        }

        io?.Dispose();
        io = null;
    }

    private static bool RemuxTo(string sourcePath, string destPath)
    {
        RecorderNative.Load();
        AVFormatContext* input = null;
        AVFormatContext* output = null;
        RecorderIo? inIo = null;
        RecorderIo? outIo = null;
        AVPacket* packet = null;
        GCHandle readContextHandle = default;
        try
        {
            input = OpenInput(sourcePath, out inIo);
            int mapVideo = -1, mapAudio = -1;
            for (uint i = 0; i < input->nb_streams; i++)
            {
                var type = input->streams[i]->codecpar->codec_type;
                if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && mapVideo < 0) mapVideo = (int)i;
                else if (type == AVMediaType.AVMEDIA_TYPE_AUDIO && mapAudio < 0) mapAudio = (int)i;
            }

            if (mapVideo < 0) return false;
            packet = ffmpeg.av_packet_alloc();
            if (packet == null) throw new OutOfMemoryException("av_packet_alloc");

            // Find out whether the audio track carries anything at all; an empty one is dropped from the final file.
            var audioPackets = 0;
            int r;
            while ((r = ffmpeg.av_read_frame(input, packet)) >= 0)
            {
                if (packet->stream_index == mapAudio) audioPackets++;
                ffmpeg.av_packet_unref(packet);
            }

            if (r != ffmpeg.AVERROR_EOF) throw new FfmpegException(r, "scan recorded file");
            if (audioPackets == 0) mapAudio = -1;
            CloseInput(ref input, ref inIo);

            input = OpenInput(sourcePath, out inIo);
            output = ffmpeg.avformat_alloc_context();
            if (output == null) throw new OutOfMemoryException("avformat_alloc_context");
            var mp4 = ffmpeg.av_guess_format("mp4", null, null);
            if (mp4 == null) throw new FfmpegException(ffmpeg.AVERROR(ffmpeg.EINVAL), "mp4 muxer");
            output->oformat = mp4;
            output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            var outStream = new FileStream(ExtendedPath(destPath), FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.None);
            outIo = new RecorderIo(outStream, read: true, write: true, seek: true);
            output->pb = outIo.Attach();
            // Faststart rewrites the file after the trailer; FFmpeg reopens the output through io_open.
            // With custom IO there is no URL, so supply a read-only handle on the same temporary file.
            readContextHandle = GCHandle.Alloc(new RemuxReadContext(destPath));
            output->opaque = (void*)GCHandle.ToIntPtr(readContextHandle);
            output->io_open = OpenReadThunk;
            output->io_close2 = CloseReadThunk;

            var vs = ffmpeg.avformat_new_stream(output, null);
            if (vs == null) throw new OutOfMemoryException("avformat_new_stream");
            Ffmpeg.Check(ffmpeg.avcodec_parameters_copy(vs->codecpar, input->streams[mapVideo]->codecpar), "copy video parameters");
            vs->codecpar->codec_tag = input->streams[mapVideo]->codecpar->codec_tag;
            vs->time_base = input->streams[mapVideo]->time_base;
            vs->avg_frame_rate = input->streams[mapVideo]->avg_frame_rate;
            vs->r_frame_rate = input->streams[mapVideo]->r_frame_rate;
            var outVideo = vs->index;
            var outAudio = -1;
            if (mapAudio >= 0)
            {
                var aas = ffmpeg.avformat_new_stream(output, null);
                if (aas == null) throw new OutOfMemoryException("avformat_new_stream");
                Ffmpeg.Check(ffmpeg.avcodec_parameters_copy(aas->codecpar, input->streams[mapAudio]->codecpar), "copy audio parameters");
                aas->codecpar->codec_tag = input->streams[mapAudio]->codecpar->codec_tag;
                aas->codecpar->initial_padding = AacEncoderDelay;
                aas->codecpar->trailing_padding = 0;
                aas->time_base = input->streams[mapAudio]->time_base;
                outAudio = aas->index;
            }

            AVDictionary* opts = null;
            ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
            ffmpeg.av_dict_set(&opts, "use_editlist", "1", 0);
            r = ffmpeg.avformat_write_header(output, &opts);
            if (opts != null) ffmpeg.av_dict_free(&opts);
            Ffmpeg.Check(r, "write remux header");

            while ((r = ffmpeg.av_read_frame(input, packet)) >= 0)
            {
                var index = packet->stream_index;
                var outIndex = index == mapVideo ? outVideo : index == mapAudio ? outAudio : -1;
                if (outIndex < 0)
                {
                    ffmpeg.av_packet_unref(packet);
                    continue;
                }

                ffmpeg.av_packet_rescale_ts(packet, input->streams[index]->time_base, output->streams[outIndex]->time_base);
                if (index == mapAudio)
                {
                    // The AAC encoder emits 1024 priming samples before the first recorded sample.
                    // Shift the track back so the movie edit list trims that priming exactly.
                    packet->pts -= AacEncoderDelay;
                    packet->dts -= AacEncoderDelay;
                }
                packet->stream_index = outIndex;
                packet->pos = -1;
                r = ffmpeg.av_interleaved_write_frame(output, packet);
                if (r < 0) throw new FfmpegException(r, "remux packet");
                ffmpeg.av_packet_unref(packet);
            }

            if (r != ffmpeg.AVERROR_EOF) throw new FfmpegException(r, "remux read");
            r = ffmpeg.av_write_trailer(output);
            if (r < 0) throw new FfmpegException(r, "write remux trailer");
            ffmpeg.avio_flush(output->pb);
            if (output->pb->error < 0) throw new FfmpegException(output->pb->error, "flush remux");
            if (outIo.Error != null) throw new IOException(outIo.Error);
            outStream.Flush(flushToDisk: true);
            return true;
        }
        finally
        {
            if (packet != null)
            {
                var p = packet;
                packet = null;
                ffmpeg.av_packet_free(&p);
            }

            if (output != null)
            {
                var o = output;
                output = null;
                if (o->pb != null) o->pb = null; // owned by outIo
                ffmpeg.avformat_free_context(o);
            }

            if (readContextHandle.IsAllocated) readContextHandle.Free();
            outIo?.Dispose();
            CloseInput(ref input, ref inIo);
        }
    }

    private sealed class RemuxReadContext
    {
        public RemuxReadContext(string path) => Path = path;
        public string Path { get; }
    }

    private static readonly AVFormatContext_io_open OpenReadThunk = OpenReadCallback;
    private static readonly AVFormatContext_io_close2 CloseReadThunk = CloseReadCallback;

    private static int OpenReadCallback(AVFormatContext* s, AVIOContext** pb, string url, int flags, AVDictionary** options)
    {
        try
        {
            if (s == null || pb == null || s->opaque == null) return -22;
            if (GCHandle.FromIntPtr((IntPtr)s->opaque).Target is not RemuxReadContext context) return -22;
            var stream = new FileStream(ExtendedPath(context.Path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            var io = new RecorderIo(stream, read: true, write: false, seek: true);
            try
            {
                *pb = io.Attach();
            }
            catch
            {
                io.Dispose();
                throw;
            }

            return 0;
        }
        catch (Exception ex)
        {
            MediaLog.Debug("recorder: reopen for faststart failed: " + ex.Message);
            return -5;
        }
    }

    private static int CloseReadCallback(AVFormatContext* s, AVIOContext* pb)
    {
        try
        {
            if (pb != null && pb->opaque != null && GCHandle.FromIntPtr((IntPtr)pb->opaque).Target is RecorderIo io)
                io.Dispose();
        }
        catch (Exception ex)
        {
            MediaLog.Debug("recorder: close faststart input failed: " + ex.Message);
        }

        return 0;
    }

    private static string ExtendedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    public void Abort()
    {
        if (_disposed) return;
        Cleanup();
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        if (_aacFrame != null)
        {
            var f = _aacFrame;
            _aacFrame = null;
            ffmpeg.av_frame_free(&f);
        }

        if (_aac != null)
        {
            var c = _aac;
            _aac = null;
            ffmpeg.avcodec_free_context(&c);
        }

        FreePacket(ref _heldVideo);
        FreePacket(ref _buildVideo);
        FreePacket(ref _heldAudio);
        FreePacket(ref _buildAudio);

        if (_fmt != null)
        {
            var f = _fmt;
            _fmt = null;
            if (f->pb != null) f->pb = null; // the pb belongs to _io
            ffmpeg.avformat_free_context(f);
        }

        foreach (var entry in _audioPending.Values) ArrayPool<byte>.Shared.Return(entry.Data);
        _audioPending.Clear();
        _opusDecoder?.Dispose();
        _opusDecoder = null;
        _io.Dispose();
    }

    private static void FreePacket(ref AVPacket* packet)
    {
        if (packet == null) return;
        var p = packet;
        packet = null;
        ffmpeg.av_packet_free(&p);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Cleanup();
    }
}
