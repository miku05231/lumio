using System.Text.Json;
using System.Text.Json.Serialization;
using Lumio.Core;

namespace Lumio.App.Services;

/// <summary>
/// Reads and writes <see cref="PictureMode"/> by name so ui.json stays readable. Anything unknown
/// (an unknown name, a number, null, an object) reads as Custom instead of breaking the whole file.
/// </summary>
public sealed class PictureModeJsonConverter : JsonConverter<PictureMode>
{
    public override PictureMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (text is not null)
            {
                foreach (var mode in Enum.GetValues<PictureMode>())
                {
                    if (string.Equals(mode.ToString(), text, StringComparison.OrdinalIgnoreCase))
                        return mode;
                }
            }
            return PictureMode.Custom;
        }
        reader.Skip();
        return PictureMode.Custom;
    }

    public override void Write(Utf8JsonWriter writer, PictureMode value, JsonSerializerOptions options)
        => writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString() : nameof(PictureMode.Custom));
}

/// <summary>The picture presets a person can pick for a session.</summary>
[JsonConverter(typeof(PictureModeJsonConverter))]
public enum PictureMode
{
    Clear,
    Game,
    Saver,
    Custom,
}

/// <summary>The picture values remembered for one device, in the spelling of <see cref="LumioSettings"/>.</summary>
public sealed record DevicePicture(PictureMode Mode, string Resolution, int Fps, int BitrateKbps, string Codec);

/// <summary>
/// Turns a <see cref="PictureMode"/> into request values for a monitor and a set of usable codecs,
/// recognises values that are one of the presets, and keeps one picture per device.
/// Pure functions: no clock, no files, no UI; broken stored values fall back to the defaults.
/// </summary>
public static class PictureModes
{
    /// <summary>Most devices that keep their own picture; the least recently used one is dropped first.</summary>
    public const int MaxDevices = 100;

    private static readonly int[] GameRates = [30, 60, 90, 120, 144];
    private static readonly int[] RateChoices = [30, 60, 90, 120, 144, 240];
    private static readonly string[] ResolutionChoices = ["native", "local", "1280x720", "1920x1080", "2560x1440", "3840x2160"];
    private static readonly string[] CodecChoices = ["auto", "h264", "hevc", "av1"];

    // Lowest delay first: H.264 decodes fastest on nearly every chip, then HEVC, then AV1.
    private static readonly VideoCodec[] GameCodecOrder = [VideoCodec.H264, VideoCodec.Hevc, VideoCodec.Av1];

    /// <summary>Every mode in the order the picker shows them.</summary>
    public static IReadOnlyList<PictureMode> All { get; } =
        [PictureMode.Clear, PictureMode.Game, PictureMode.Saver, PictureMode.Custom];

    /// <summary>The name shown to the person.</summary>
    public static string Label(PictureMode mode) => mode switch
    {
        PictureMode.Clear => "清晰",
        PictureMode.Game => "游戏",
        PictureMode.Saver => "省流量",
        _ => "自定义",
    };

    /// <summary>
    /// Values for a mode on a monitor. <paramref name="sharedCodecs"/> are the codecs the sender and this device can both do;
    /// Game picks the one with the least delay among them and falls back to "auto" when none is known.
    /// </summary>
    public static DevicePicture Resolve(PictureMode mode, int monitorWidth, int monitorHeight, int monitorHz, IEnumerable<VideoCodec>? sharedCodecs = null)
    {
        switch (mode)
        {
            case PictureMode.Clear:
                return new DevicePicture(PictureMode.Clear, "native", 60, 0, "auto");
            case PictureMode.Game:
                return new DevicePicture(PictureMode.Game, "local", GameRate(monitorHz), 0, GameCodec(sharedCodecs));
            case PictureMode.Saver:
                return new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto");
            default:
                return new DevicePicture(PictureMode.Custom, "native", 60, 0, "auto");
        }
    }

    /// <summary>Names the preset a set of values belongs to, or Custom when it is none of them.</summary>
    public static PictureMode Identify(string? resolution, int fps, int bitrateKbps, string? codec, int monitorWidth, int monitorHeight, int monitorHz, IEnumerable<VideoCodec>? sharedCodecs = null)
    {
        if (!IsResolution(resolution) || !IsFps(fps) || !IsBitrate(bitrateKbps) || !IsCodec(codec))
            return PictureMode.Custom;

        foreach (var mode in new[] { PictureMode.Clear, PictureMode.Game, PictureMode.Saver })
        {
            var preset = Resolve(mode, monitorWidth, monitorHeight, monitorHz, sharedCodecs);
            if (preset.Resolution == resolution && preset.Fps == fps && preset.BitrateKbps == bitrateKbps && preset.Codec == codec)
                return mode;
        }
        return PictureMode.Custom;
    }

    /// <summary>Names the preset a stored picture belongs to (see the other overload).</summary>
    public static PictureMode Identify(DevicePicture? picture, int monitorWidth, int monitorHeight, int monitorHz, IEnumerable<VideoCodec>? sharedCodecs = null)
        => picture is null
            ? PictureMode.Custom
            : Identify(picture.Resolution, picture.Fps, picture.BitrateKbps, picture.Codec, monitorWidth, monitorHeight, monitorHz, sharedCodecs);

    /// <summary>
    /// The picture to use for a device: its own saved preset, or the general settings when it has none.
    /// The general settings follow every change; a saved preset stays. Broken or unknown values fall back to the defaults.
    /// A device that has an entry (even a broken one) counts as used and moves to the newest position.
    /// </summary>
    public static DevicePicture Get(Dictionary<string, DevicePicture>? devices, string? deviceId, LumioSettings? defaults)
    {
        var fallback = FromSettings(defaults);
        if (devices is null || string.IsNullOrEmpty(deviceId) || !devices.TryGetValue(deviceId, out var stored))
            return fallback;
        Touch(devices, deviceId);
        return stored is not null && IsUsable(stored) && IsConsistent(stored) ? stored : fallback;
    }

    /// <summary>
    /// Remembers a picture for a device and makes it the most recently used one.
    /// At most <see cref="MaxDevices"/> devices are kept; the least recently used entry leaves first.
    /// </summary>
    public static void Set(Dictionary<string, DevicePicture>? devices, string? deviceId, DevicePicture? picture)
    {
        if (devices is null || string.IsNullOrEmpty(deviceId) || picture is null)
            return;

        var ordered = new List<KeyValuePair<string, DevicePicture>>(devices.Count + 1);
        foreach (var pair in devices)
        {
            if (!devices.Comparer.Equals(pair.Key, deviceId))
                ordered.Add(pair);
        }
        ordered.Add(new KeyValuePair<string, DevicePicture>(deviceId, picture));

        var skip = Math.Max(0, ordered.Count - MaxDevices);
        devices.Clear();
        for (var i = skip; i < ordered.Count; i++)
            devices[ordered[i].Key] = ordered[i].Value;
    }

    /// <summary>Drops the picture saved for a device; true when there was one.</summary>
    public static bool Forget(Dictionary<string, DevicePicture>? devices, string? deviceId)
        => devices is not null && !string.IsNullOrEmpty(deviceId) && devices.Remove(deviceId);

    // ---------------------------------------------------------------- presets

    private static int GameRate(double monitorHz)
    {
        var hz = double.IsFinite(monitorHz) && monitorHz > 0 ? monitorHz : 60;
        // 1.02 lets 59.94, 119.88 and 143.98 Hz panels reported slightly low still get 60, 120 and 144.
        var limit = hz * 1.02;
        var best = 0;
        foreach (var rate in GameRates)
        {
            if (rate <= limit)
                best = rate;
        }
        return best > 0 ? best : 30;
    }

    private static string GameCodec(IEnumerable<VideoCodec>? sharedCodecs)
    {
        if (sharedCodecs is null)
            return "auto";
        var usable = new HashSet<VideoCodec>();
        foreach (var codec in sharedCodecs)
        {
            if (Enum.IsDefined(codec))
                usable.Add(codec);
        }
        foreach (var codec in GameCodecOrder)
        {
            if (usable.Contains(codec))
                return CodecName(codec);
        }
        return "auto";
    }

    private static string CodecName(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => "h264",
        VideoCodec.Hevc => "hevc",
        VideoCodec.Av1 => "av1",
        _ => "auto",
    };

    // ---------------------------------------------------------------- validation

    private static bool IsResolution(string? value) => value is not null && Array.IndexOf(ResolutionChoices, value) >= 0;

    private static bool IsFps(int value) => Array.IndexOf(RateChoices, value) >= 0;

    private static bool IsBitrate(int value) => value == 0 || value is >= 2000 and <= 150000;

    private static bool IsCodec(string? value) => value is not null && Array.IndexOf(CodecChoices, value) >= 0;

    private static bool IsUsable(DevicePicture picture)
        => Enum.IsDefined(picture.Mode)
            && IsResolution(picture.Resolution)
            && IsFps(picture.Fps)
            && IsBitrate(picture.BitrateKbps)
            && IsCodec(picture.Codec);

    // A saved preset must still look like that preset; otherwise it is broken and the defaults win.
    private static bool IsConsistent(DevicePicture picture) => picture.Mode switch
    {
        PictureMode.Clear => picture is { Resolution: "native", Fps: 60, BitrateKbps: 0, Codec: "auto" },
        PictureMode.Saver => picture is { Resolution: "1920x1080", Fps: 30, BitrateKbps: 6000, Codec: "auto" },
        PictureMode.Game => picture.Resolution == "local" && picture.BitrateKbps == 0 && Array.IndexOf(GameRates, picture.Fps) >= 0,
        PictureMode.Custom => true,
        _ => false,
    };

    private static DevicePicture FromSettings(LumioSettings? settings)
    {
        var resolution = settings?.Resolution;
        if (resolution is null || !IsResolution(resolution))
            resolution = "native";
        var fps = settings is not null && IsFps(settings.Fps) ? settings.Fps : 60;
        var bitrate = settings is not null && IsBitrate(settings.BitrateKbps) ? settings.BitrateKbps : 0;
        var codec = settings?.Codec;
        if (codec is null || !IsCodec(codec))
            codec = "auto";
        return new DevicePicture(ModeOf(resolution, fps, bitrate, codec), resolution, fps, bitrate, codec);
    }

    // Without a monitor and codecs the Game preset cannot be recognised, so only the fixed presets get a name here.
    private static PictureMode ModeOf(string resolution, int fps, int bitrateKbps, string codec)
    {
        if (resolution == "native" && fps == 60 && bitrateKbps == 0 && codec == "auto")
            return PictureMode.Clear;
        if (resolution == "1920x1080" && fps == 30 && bitrateKbps == 6000 && codec == "auto")
            return PictureMode.Saver;
        return PictureMode.Custom;
    }

    // ---------------------------------------------------------------- recency

    // The dictionary's enumeration order is the recency order; rebuilding moves the touched key to the end.
    // (.NET reuses freed slots, so Remove + Add alone would not move it.)
    private static void Touch(Dictionary<string, DevicePicture> devices, string key)
    {
        var ordered = new List<KeyValuePair<string, DevicePicture>>(devices.Count);
        var found = false;
        KeyValuePair<string, DevicePicture> touched = default;
        foreach (var pair in devices)
        {
            if (!found && devices.Comparer.Equals(pair.Key, key))
            {
                touched = pair;
                found = true;
            }
            else
            {
                ordered.Add(pair);
            }
        }
        if (!found)
            return;
        ordered.Add(touched);
        devices.Clear();
        foreach (var pair in ordered)
            devices[pair.Key] = pair.Value;
    }
}
