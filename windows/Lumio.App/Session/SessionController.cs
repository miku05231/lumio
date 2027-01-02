using System.Diagnostics;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Lumio.App.Services;

/// <summary>One remote screen the user works with. It outlives single connections: changing the
/// resolution or retrying replaces the IViewerSession, the window stays.</summary>
public sealed class SessionController
{
    private readonly Hub _hub;
    private bool _closed;
    private int _generation;

    public string Target { get; }
    public RemoteDevice? Device { get; private set; }
    public IViewerSession? Session { get; private set; }
    public SessionStats? Stats { get; private set; }
    public StreamMode Mode { get; private set; }
    public string? DisplayId { get; private set; }
    public bool Muted { get; private set; }
    public double Volume { get; private set; }
    public bool Privacy { get; private set; }
    /// <summary>Watch-only sessions receive pictures and sound but their input is ignored.</summary>
    public SessionRole Role { get; private set; } = SessionRole.Control;
    public ISessionExtras? Extras { get; private set; }
    public bool IsWatching => Role == SessionRole.Watch || Extras?.IsWatching == true;
    public int ViewerCount => Extras?.ViewerCount ?? 0;
    public bool ViewOnly { get; private set; }
    public bool MuteHost { get; private set; }
    public bool LockOnEnd { get; private set; }
    /// <summary>PNG of the last picture; it stays visible while no live picture arrives.</summary>
    public byte[]? LastPicture { get; private set; }
    /// <summary>Set while this session is being recorded. It goes on over reconnects and changes of the picture.</summary>
    public IMediaRecorder? Recorder { get; private set; }
    public DateTimeOffset Since { get; private set; } = DateTimeOffset.Now;
    /// <summary>Shown when Connect itself failed and there is no session to ask.</summary>
    public string? OwnError { get; private set; }

    public event Action? Changed, StatsUpdated, SessionReplaced, Closed;
    public event Action<CursorShape>? CursorChanged;
    public event Action<string>? Notice;

    public SessionController(Hub hub, string target, StreamMode mode)
    {
        (_hub, Target, Mode) = (hub, target, mode);
        Device = hub.Device(target);
        Volume = Math.Clamp(hub.Store.Value.Volume, 0, 1);
    }

    public string Name => Device?.Name ?? Target;
    public SessionPhase Phase => OwnError != null ? SessionPhase.Ended : Session?.Phase ?? SessionPhase.Connecting;
    public string? EndReason => OwnError ?? Session?.EndReason;
    public bool IsPhone => Device?.Kind is DeviceKind.Phone or DeviceKind.Tablet;
    public LumioSettings Settings => _hub.Settings;

    /// <summary>Resolution, frame rate, bitrate and codec for this device: its own, or the general ones.</summary>
    public DevicePicture Picture => _asked ?? Stored;

    /// <summary>What the next connection begins with. The general settings can change while a session runs.</summary>
    private DevicePicture Stored => PictureModes.Get(_hub.Store.Value.Pictures, Known, _hub.Settings);
    /// <summary>What the running session was asked for.</summary>
    private DevicePicture? _asked;
    /// <summary>A device reached by its address has no id until it has answered.</summary>
    private string? Known => string.IsNullOrEmpty(Device?.Id) ? null : Device.Id;
    private bool _nameless;
    private FrameworkSize _screen;
    private Task _quitting = Task.CompletedTask;

    /// <summary>Remembers new values for this device. The running stream takes them over at once where it can; returns true when it has to be
    /// started again for them.</summary>
    public bool SetPicture(DevicePicture next)
    {
        var before = Picture;
        if (Known is { } id) PictureModes.Set(_hub.Store.Value.Pictures, id, next);
        else (_hub.Settings.Resolution, _hub.Settings.Fps, _hub.Settings.BitrateKbps, _hub.Settings.Codec) = (next.Resolution, next.Fps, next.BitrateKbps, next.Codec);
        _hub.Store.Touch();
        if (Known == null) _hub.SaveSettings();
        return Apply(before, next);
    }

    private bool Apply(DevicePicture before, DevicePicture next)
    {
        if (_asked != null) _asked = next;
        ShowFor(next);
        if (next.Resolution != before.Resolution || next.Codec != before.Codec) return true;
        if (next.Fps != before.Fps) Session?.SetFps(next.Fps);
        if (next.BitrateKbps != before.BitrateKbps) Session?.SetBitrate(next.BitrateKbps);
        return false;
    }

    /// <summary>In a game the least delay counts, else even motion.</summary>
    private void ShowFor(DevicePicture picture)
    {
        if (Session?.Presenter is { } p) p.LowestDelay = picture.Mode == PictureMode.Game || Recognise?.Invoke(picture) == PictureMode.Game;
    }

    /// <summary>Set by the view, which knows the monitor: values from the general settings can be those of a mode as well.</summary>
    public Func<DevicePicture, PictureMode>? Recognise
    {
        get => _recognise;
        set { _recognise = value; ShowFor(Picture); }
    }
    private Func<DevicePicture, PictureMode>? _recognise;

    public StreamRequest BuildRequest(FrameworkSize screen)
    {
        var s = Stored;
        (int w, int h) = s.Resolution.Split('x') is [var a, var b] && int.TryParse(a, out int pw) && int.TryParse(b, out int ph) ? (pw, ph) : (0, 0);
        if (s.Resolution == "local") (w, h) = (screen.Width, screen.Height);
        // An extended screen has no native size of its own; it takes the size of the monitor it is shown on.
        if (Mode == StreamMode.Extend && w == 0) (w, h) = (screen.Width, screen.Height);
        VideoCodec[] codecs = s.Codec switch
        {
            "h264" => [VideoCodec.H264],
            "hevc" => [VideoCodec.Hevc, VideoCodec.H264],
            "av1" => [VideoCodec.Av1, VideoCodec.Hevc, VideoCodec.H264],
            _ => [VideoCodec.Hevc, VideoCodec.Av1, VideoCodec.H264],
        };
        return new StreamRequest(Mode, DisplayId, w, h, s.Fps, s.BitrateKbps, codecs, !Muted);
    }

    /// <summary>The first start. An earlier session with this device may still be saying goodbye, as the page is free from the moment it ends;
    /// the other side would take a second one of this computer for somebody else and call itself busy.</summary>
    public async Task BeginAsync(FrameworkSize screen)
    {
        await _hub.Parted(Known ?? Target);
        Start(screen);
    }

    public void Start(FrameworkSize screen)
    {
        if (_closed) return; // called off before it began
        int mine = ++_generation;
        OwnError = null;
        Stats = null;
        Since = DateTimeOffset.Now;
        _screen = screen;
        _asked = Stored;
        _nameless = Known == null;
        IViewerSession session;
        try
        {
#if REAL_CORE
            if (Role == SessionRole.Watch && _hub.Node is Lumio.Core.ILumioNodeExtras real)
                session = real.Connect(Target, BuildRequest(screen), Lumio.Core.ViewerRole.Watch);
            else if (Role == SessionRole.Watch && _hub.Node is Lumio.App.Demo.DemoNode demo)
                session = demo.Connect(Target, BuildRequest(screen), true);
            else
                session = _hub.Node.Connect(Target, BuildRequest(screen));
#else
            session = Role == SessionRole.Watch && _hub.Node is Lumio.App.Demo.DemoNode demo
                ? demo.Connect(Target, BuildRequest(screen), true)
                : _hub.Node.Connect(Target, BuildRequest(screen));
#endif
        }
        catch (Exception e)
        {
            Log.Error("connect", e);
            OwnError = e.Message;
            Changed?.Invoke();
            return;
        }
        Session = session;
        Extras = session as ISessionExtras;
#if REAL_CORE
        Extras ??= session is Lumio.Core.IViewerSessionExtras realSession ? new RealExtras(realSession) : null;
#endif
        Adopt(session.Device);
        if (ViewOnly) Extras?.SetViewOnly(true);
        if (MuteHost) Extras?.SetMuteHost(true);
        if (LockOnEnd) Extras?.SetLockOnEnd(true);
        _privacyAgain = Privacy;
        ShowFor(_asked);
        session.Audio.Volume = Volume;
        session.Audio.Muted = Muted;
        if (Recorder != null) session.Record(Recorder);
        void Mine(Action a) => _hub.Ui(() => { if (mine == _generation && !_closed) a(); });
        session.Changed += () => Mine(OnChanged);
        session.StatsUpdated += s => Mine(() => { Stats = s; StatsUpdated?.Invoke(); });
        session.CursorChanged += c => Mine(() => CursorChanged?.Invoke(c));
        session.Notice += t => Mine(() => Notice?.Invoke(t));
        SessionReplaced?.Invoke();
        OnChanged();
    }

    private bool _privacyAgain;

    /// <summary>A device reached by its address is nameless until it answers, at every new start. What is known already stays.</summary>
    private void Adopt(RemoteDevice? d)
    {
        if (d != null && (!string.IsNullOrEmpty(d.Id) || Known == null)) Device = d;
    }

    private void OnChanged()
    {
        // The other side says only with the stream whether it can cover its screen.
        if (_privacyAgain && Session is { Phase: SessionPhase.Streaming } ready)
        {
            _privacyAgain = false;
            if (ready.Caps.Privacy) ready.SetPrivacy(true); else Privacy = false;
        }
        Adopt(Session?.Device);
        if (_nameless && Known != null && _asked is { } asked)
        {
            // Only now it is clear which device this is, and it may have values of its own.
            _nameless = false;
            if (Apply(asked, Stored)) RestartAsync(_screen).Watch("values of this device");
        }
        if (DisplayId == null && Session is { } s && s.Displays.Count > 0) DisplayId = (s.Displays.FirstOrDefault(d => d.Primary) ?? s.Displays[0]).Id;
        if (Phase is SessionPhase.Reconnecting or SessionPhase.Ended) KeepPictureAsync().Watch("last picture");
        Changed?.Invoke();
        _hub.RaiseSessions();
    }

    /// <summary>Reading back and packing a large picture takes tens of milliseconds, so it happens on a worker.</summary>
    private async Task KeepPictureAsync()
    {
        if (Session?.Presenter is not { } p) return;
        try { if (await Task.Run(p.Snapshot) is { } png) LastPicture = png; }
        catch (Exception e) { Log.Error("last picture", e); }
    }

    /// <summary>Connects again with the current settings; used for resolution, codec, mode and retry.</summary>
    public async Task RestartAsync(FrameworkSize screen)
    {
        // Two changes in quick succession lead here twice. Only the last one starts a session, and not before every old one is gone:
        // the other side takes a second session of this device for somebody else.
        int mine = ++_generation;
        await KeepPictureAsync();
        if (_closed || mine != _generation) return;
        var old = Session;
        Session = null;
        SessionReplaced?.Invoke();
        Changed?.Invoke();
        if (old != null) _quitting = Task.WhenAll(_quitting, Quit(old));
        await _quitting;
        if (!_closed && mine == _generation) Start(screen);
    }

    public Task SetModeAsync(StreamMode mode, FrameworkSize screen)
    {
        if (mode == Mode) return Task.CompletedTask;
        Mode = mode;
        DisplayId = null;
        return RestartAsync(screen);
    }

    public void SelectDisplay(string id) { DisplayId = id; Session?.SelectDisplay(id); Changed?.Invoke(); }
    public void SetPrivacy(bool on) { Privacy = on; Session?.SetPrivacy(on); Changed?.Invoke(); }
    public void SetRole(SessionRole role) => Role = role;
    public void SetViewOnly(bool on) { ViewOnly = on; Extras?.SetViewOnly(on); Changed?.Invoke(); }
    public void SetMuteHost(bool on) { MuteHost = on; Extras?.SetMuteHost(on); Changed?.Invoke(); }
    public void SetLockOnEnd(bool on) { LockOnEnd = on; Extras?.SetLockOnEnd(on); Changed?.Invoke(); }

    public void StartRecording(IMediaRecorder recorder)
    {
        if (Recorder != null) throw new InvalidOperationException("already recording");
        Recorder = recorder;
        // A full disk or the like: what there is gets saved, and the reason is told.
        recorder.Failed += why => _hub.Ui(() => { if (Recorder == recorder) StopRecordingAsync(why).Watch("recording failed"); });
        Session?.Record(recorder);
        Changed?.Invoke();
    }

    /// <summary>Ends the recording, says where it is and returns its files.</summary>
    public Task<IReadOnlyList<string>> StopRecordingAsync(string? why = null)
    {
        var saving = FinishRecordingAsync(why);
        _hub.Saving(saving);
        return saving;
    }

    private async Task<IReadOnlyList<string>> FinishRecordingAsync(string? why)
    {
        if (Recorder is not { } r) return [];
        Recorder = null;
        Session?.Record(null);
        Changed?.Invoke();
        IReadOnlyList<string> files = [];
        try { files = await Task.Run(r.FinishAsync); }
        catch (Exception e) { Log.Error("recording", e); why ??= "录像没有完整保存"; }
        finally { r.Dispose(); }
        if (files.Count == 0) _hub.Say(why ?? "还没有画面，没有录到内容", NoticeKind.Warning, keep: true);
        else _hub.Say(why ?? (files.Count == 1 ? "录像已保存" : $"录像已保存，共 {files.Count} 个文件"), why == null ? NoticeKind.Info : NoticeKind.Warning, "打开文件夹", () => _hub.Reveal(files[^1]), keep: true);
        return files;
    }

    public void SetMuted(bool on)
    {
        Muted = on;
        if (Session is { } s) { s.Audio.Muted = on; s.SetAudio(!on); }
        Changed?.Invoke();
    }

    public void SetVolume(double v)
    {
        Volume = Math.Clamp(v, 0, 1);
        if (Session != null) Session.Audio.Volume = Volume;
        _hub.Store.Value.Volume = Volume;
        _hub.Store.Touch();
    }

    /// <summary>Presses the keys in order and releases them in reverse.</summary>
    public void Chord(params ushort[] keys)
    {
        if (Session is not { } s) return;
        foreach (var k in keys) s.Key(k, 0, true);
        for (int i = keys.Length - 1; i >= 0; i--) s.Key(keys[i], 0, false);
    }

    public Task CloseAsync()
    {
        if (_closed) return Task.CompletedTask;
        _closed = true;
        string with = Known ?? Target;
        var parting = PartAsync();
        _hub.Parting(with, parting);
        return parting;
    }

    private async Task PartAsync()
    {
        _generation++;
        _hub.Sessions.Remove(this);
        var s = Session;
        // The file is completed while the session goes away; nothing waits for it.
        if (Recorder != null) StopRecordingAsync().Watch("recording at the end");
        if (Phase == SessionPhase.Streaming) await KeepPictureAsync();
        if (LastPicture is { } png && Device is { } d)
        {
            try { _hub.Screens.Put(d.Id, await Pictures.ShrinkAsync(png, 960)); }
            catch (Exception e) { Log.Error("device picture", e); }
        }
        Closed?.Invoke();
        _hub.RaiseSessions();
        Session = null;
        if (s != null) await Quit(s);
    }

    private static async Task Quit(IViewerSession s)
    {
        // Disposing joins threads of the presenter, so it must not hold up the UI thread.
        try { s.ReleaseAll(); await Task.Run(async () => await s.DisposeAsync()); }
        catch (Exception e) { Log.Error("session close", e); }
    }
}

public readonly record struct FrameworkSize(int Width, int Height);

public static class Pictures
{
    public static async Task<byte[]> ShrinkAsync(byte[] png, uint longest)
    {
        using var input = new MemoryStream(png).AsRandomAccessStream();
        var dec = await BitmapDecoder.CreateAsync(input);
        double k = Math.Min(1, longest / (double)Math.Max(dec.PixelWidth, dec.PixelHeight));
        if (k >= 1) return png;
        uint w = (uint)(dec.PixelWidth * k), h = (uint)(dec.PixelHeight * k);
        var data = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant }, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var px = data.DetachPixelData();
        return await Task.Run(() => Png.Encode(px, (int)w, (int)h, (int)w * 4));
    }
}
