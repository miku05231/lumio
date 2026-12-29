#if REAL_CORE
using Lumio.Core;

namespace Lumio.App.Services;

/// <summary>Connects the core's mute switch to the media engine, creating the output-device handle only while muted.</summary>
internal sealed class MediaSpeakerMute : ISpeakerMute, IDisposable
{
    private Lumio.Media.SpeakerMute? _inner;

    public bool On
    {
        get => _inner is not null;
        set
        {
            if (value == (_inner is not null)) return;
            if (value)
            {
                _inner = new Lumio.Media.SpeakerMute();
            }
            else
            {
                var inner = _inner;
                _inner = null;
                inner?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        _inner?.Dispose();
        _inner = null;
    }
}

/// <summary>Test double for the host mute path: counts requests instead of changing this computer's speakers.</summary>
internal sealed class CountingSpeakerMute : ISpeakerMute
{
    public static CountingSpeakerMute? Current { get; private set; }
    public int OnCount { get; private set; }
    public int OffCount { get; private set; }
    private bool _on;
    public bool On
    {
        get => _on;
        set
        {
            if (value == _on) return;
            _on = value;
            if (value) OnCount++; else OffCount++;
        }
    }

    public CountingSpeakerMute() { Current = this; }
}
#endif
