using System.Diagnostics;
using Lumio.Core;

namespace Lumio.App.Demo;

/// <summary>Counts time and leaves an empty file, so that the interface can be tried without a stream.</summary>
public sealed class DemoRecorder(string file) : IMediaRecorder
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    public IReadOnlyList<string> Files => [file];
    public TimeSpan Length => _clock.Elapsed;
    public long Bytes => _clock.ElapsedMilliseconds * 1500;
    public event Action<string>? Failed;
    public void Fail(string why) => Failed?.Invoke(why);
    public void Video(ReadOnlySpan<byte> frame, bool keyFrame, long ticks, VideoFormat format) { }
    public void Audio(uint sequence, ReadOnlySpan<byte> opus, long ticks) { }
    public async Task<IReadOnlyList<string>> FinishAsync()
    {
        _clock.Stop();
        await File.WriteAllBytesAsync(file, []);
        return Files;
    }
    public void Dispose() => _clock.Stop();
}
