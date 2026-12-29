using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumio.Core;

/// <summary>JSON control messages of PROTOCOL.md 3. Values from the network are not trusted: readers clean and clamp them.</summary>
abstract class Msg
{
    [JsonPropertyOrder(-1)] public abstract string T { get; }
}

sealed class HelloMsg : Msg
{
    public override string T => "hello";
    public int V { get; set; } = 1;
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public string? Os { get; set; }
    public string? AppVersion { get; set; }
    public string? Purpose { get; set; }
}

sealed class WelcomeMsg : Msg
{
    public override string T => "welcome";
    public int V { get; set; } = 1;
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public string? Os { get; set; }
    public string? AppVersion { get; set; }
    public bool Trusted { get; set; }
    public List<DisplayInfo>? Displays { get; set; } = [];
    public WireCaps? Caps { get; set; } = Wire.NoCaps;
}

sealed class PairMsg : Msg { public override string T => "pair"; public string? Commit { get; set; } }
sealed class PairNonceMsg : Msg { public override string T => "pairNonce"; public string? Nonce { get; set; } }
sealed class PairRevealMsg : Msg { public override string T => "pairReveal"; public string? Nonce { get; set; } }
sealed class PairResultMsg : Msg { public override string T => "pairResult"; public bool Ok { get; set; } public string? Reason { get; set; } }

sealed class StartMsg : Msg
{
    public override string T => "start";
    public string? Mode { get; set; }
    public string? DisplayId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public int BitrateKbps { get; set; }
    public List<string>? Codecs { get; set; }
    public bool Audio { get; set; }
    public int MaxDatagram { get; set; } = Datagram.DefaultSize;
    /// <summary>Addition to version 1: "control" (default) or "watch".</summary>
    public string? Role { get; set; }
}

sealed class StopMsg : Msg { public override string T => "stop"; }
sealed class IdrMsg : Msg { public override string T => "idr"; public long LastGood { get; set; } }

sealed class StatsMsg : Msg
{
    public override string T => "stats";
    public long FramesOk { get; set; }
    public long FramesLost { get; set; }
    public long ShardsLost { get; set; }
    public long ShardsTotal { get; set; }
    public long Recovered { get; set; }
    public double DecodeMs { get; set; }
    public double QueueMs { get; set; }
    public double RenderFps { get; set; }
    public double RttMs { get; set; }
}

sealed class SetMsg : Msg
{
    public override string T => "set";
    public int? BitrateKbps { get; set; }
    public int? Fps { get; set; }
    public string? DisplayId { get; set; }
    public bool? Audio { get; set; }
    public bool? AutoBitrate { get; set; }
    /// <summary>Addition to version 1: true while the viewer cannot draw the pointer itself (relative mouse mode).</summary>
    public bool? CursorInPicture { get; set; }
    /// <summary>Addition to version 1 (PROTOCOL.md 6): the host ignores this viewer's input and clipboard while true.</summary>
    public bool? ViewOnly { get; set; }
    /// <summary>Addition to version 1: the host's speakers are silent while this viewer keeps it true.</summary>
    public bool? MuteHost { get; set; }
    /// <summary>Addition to version 1: the host locks itself when this viewer's session ends, if power actions are allowed.</summary>
    public bool? LockOnEnd { get; set; }
}

sealed class ClipMsg : Msg { public override string T => "clip"; public string? Kind { get; set; } = "text"; public string? Text { get; set; } }
sealed class ClipImageMsg : Msg { public override string T => "clipImage"; public uint TransferId { get; set; } public long Size { get; set; } public string? Mime { get; set; } = "image/png"; }
sealed class PowerMsg : Msg { public override string T => "power"; public string? Action { get; set; } }
sealed class PrivacyMsg : Msg { public override string T => "privacy"; public bool On { get; set; } }
sealed class TextMsg : Msg { public override string T => "text"; public string? Text { get; set; } }
sealed class PingMsg : Msg { public override string T => "ping"; public long Id { get; set; } public long Us { get; set; } }
sealed class PongMsg : Msg { public override string T => "pong"; public long Id { get; set; } public long Us { get; set; } }

sealed class AudioInfo { public int Rate { get; set; } = 48000; public int Channels { get; set; } = 2; public int FrameMs { get; set; } = 10; }

/// <summary>
/// The capability flags as they travel on the wire. The first nine are the RemoteCaps of the contract; the last four
/// are the section 6 additions. Contracts.cs stays unchanged, so a viewer exposes only the first nine through Caps
/// and serves the rest through IViewerSessionExtras.
/// </summary>
sealed record WireCaps(bool Input, bool Touch, bool Pad, bool Clipboard, bool Files, bool Privacy, bool Extend, bool Power, bool Audio,
    bool Watch = false, bool ViewOnly = false, bool MuteHost = false, bool LockOnEnd = false)
{
    public static readonly WireCaps None = new(false, false, false, false, false, false, false, false, false);
    public RemoteCaps ToCaps() => new(Input, Touch, Pad, Clipboard, Files, Privacy, Extend, Power, Audio);
    public static WireCaps From(RemoteCaps? c) => c is null ? None : None with
    {
        Input = c.Input, Touch = c.Touch, Pad = c.Pad, Clipboard = c.Clipboard, Files = c.Files,
        Privacy = c.Privacy, Extend = c.Extend, Power = c.Power, Audio = c.Audio,
    };
}

/// <summary>started and config carry the same media fields.</summary>
abstract class MediaMsg : Msg
{
    public string? Codec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public int BitrateKbps { get; set; }
    public string? DisplayId { get; set; }
    public int FecPercent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public AudioInfo? Audio { get; set; }
    public WireCaps? Caps { get; set; }
}

sealed class StartedMsg : MediaMsg
{
    public override string T => "started";
    public uint SessionId { get; set; }
    public int UdpPort { get; set; }
    public string? Key { get; set; }
    public string? Salt { get; set; }
}

sealed class ConfigMsg : MediaMsg
{
    public override string T => "config";
    /// <summary>Addition to version 1: the frame from which these values hold.</summary>
    public uint? FirstFrame { get; set; }
}
sealed class FailedMsg : Msg { public override string T => "failed"; public string? Code { get; set; } public string? Message { get; set; } }
sealed class EndedMsg : Msg { public override string T => "ended"; public string? Reason { get; set; } }
sealed class DisplaysMsg : Msg { public override string T => "displays"; public List<DisplayInfo>? Displays { get; set; } }

sealed class CursorMsg : Msg
{
    public override string T => "cursor";
    public bool Visible { get; set; }
    public int Id { get; set; }
    public int HotX { get; set; }
    public int HotY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? Png { get; set; }
}

sealed class RumbleMsg : Msg { public override string T => "rumble"; public int Pad { get; set; } public int Low { get; set; } public int High { get; set; } }
/// <summary>Host to every viewer whenever the number of viewers changes: who may steer, and how many are there.</summary>
/// <summary>The other side has to agree first; Started or Failed follows.</summary>
sealed class WaitingMsg : Msg { public override string T => "waiting"; public string? Message { get; set; } }
sealed class ViewersMsg : Msg { public override string T => "viewers"; public int Count { get; set; } public bool Controlling { get; set; } }

sealed class OfferMsg : Msg
{
    public override string T => "offer";
    public uint TransferId { get; set; }
    public string? Name { get; set; }
    public long Size { get; set; }
    public int Index { get; set; }
    public int Count { get; set; }
}
sealed class AcceptMsg : Msg { public override string T => "accept"; public uint TransferId { get; set; } public long Offset { get; set; } }
sealed class RefuseMsg : Msg { public override string T => "refuse"; public uint TransferId { get; set; } public string? Reason { get; set; } }
sealed class DoneMsg : Msg { public override string T => "done"; public uint TransferId { get; set; } public string? Sha256 { get; set; } }
sealed class OkMsg : Msg { public override string T => "ok"; public uint TransferId { get; set; } }

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 16)]
[JsonSerializable(typeof(HelloMsg))] [JsonSerializable(typeof(WelcomeMsg))] [JsonSerializable(typeof(PairMsg))]
[JsonSerializable(typeof(PairNonceMsg))] [JsonSerializable(typeof(PairRevealMsg))] [JsonSerializable(typeof(PairResultMsg))]
[JsonSerializable(typeof(StartMsg))] [JsonSerializable(typeof(StopMsg))] [JsonSerializable(typeof(IdrMsg))]
[JsonSerializable(typeof(StatsMsg))] [JsonSerializable(typeof(SetMsg))] [JsonSerializable(typeof(ClipMsg))]
[JsonSerializable(typeof(ClipImageMsg))] [JsonSerializable(typeof(PowerMsg))] [JsonSerializable(typeof(PrivacyMsg))]
[JsonSerializable(typeof(TextMsg))] [JsonSerializable(typeof(PingMsg))] [JsonSerializable(typeof(PongMsg))]
[JsonSerializable(typeof(StartedMsg))] [JsonSerializable(typeof(ConfigMsg))] [JsonSerializable(typeof(FailedMsg))]
[JsonSerializable(typeof(EndedMsg))] [JsonSerializable(typeof(DisplaysMsg))] [JsonSerializable(typeof(CursorMsg))]
[JsonSerializable(typeof(RumbleMsg))] [JsonSerializable(typeof(OfferMsg))] [JsonSerializable(typeof(AcceptMsg))]
[JsonSerializable(typeof(RefuseMsg))] [JsonSerializable(typeof(DoneMsg))] [JsonSerializable(typeof(OkMsg))]
[JsonSerializable(typeof(ViewersMsg))] [JsonSerializable(typeof(WaitingMsg))] [JsonSerializable(typeof(WireCaps))]
[JsonSerializable(typeof(Announcement))]
sealed partial class WireJson : JsonSerializerContext;

static class Wire
{
    public static readonly WireCaps NoCaps = WireCaps.None;

    static readonly WireJson Json = new(new JsonSerializerOptions(WireJson.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static byte[] Write(Msg message) => JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), Json);
    public static byte[] Write(Announcement a) => JsonSerializer.SerializeToUtf8Bytes(a, typeof(Announcement), Json);

    /// <summary>
    /// Null for an unknown type, and for a known one whose fields have wrong types (reported through bad).
    /// Throws JsonException when the text is not a JSON object with a "t".
    /// </summary>
    public static Msg? Read(ReadOnlySpan<byte> utf8, out string type, out string? bad)
    {
        bad = null;
        type = ReadType(utf8);
        var target = type switch
        {
            "hello" => typeof(HelloMsg), "welcome" => typeof(WelcomeMsg), "pair" => typeof(PairMsg), "pairNonce" => typeof(PairNonceMsg),
            "pairReveal" => typeof(PairRevealMsg), "pairResult" => typeof(PairResultMsg), "start" => typeof(StartMsg), "stop" => typeof(StopMsg),
            "idr" => typeof(IdrMsg), "stats" => typeof(StatsMsg), "set" => typeof(SetMsg), "clip" => typeof(ClipMsg),
            "clipImage" => typeof(ClipImageMsg), "power" => typeof(PowerMsg), "privacy" => typeof(PrivacyMsg), "text" => typeof(TextMsg),
            "ping" => typeof(PingMsg), "pong" => typeof(PongMsg), "started" => typeof(StartedMsg), "config" => typeof(ConfigMsg),
            "failed" => typeof(FailedMsg), "ended" => typeof(EndedMsg), "displays" => typeof(DisplaysMsg), "cursor" => typeof(CursorMsg),
            "rumble" => typeof(RumbleMsg), "offer" => typeof(OfferMsg), "accept" => typeof(AcceptMsg), "refuse" => typeof(RefuseMsg),
            "done" => typeof(DoneMsg), "ok" => typeof(OkMsg),
            "viewers" => typeof(ViewersMsg), "waiting" => typeof(WaitingMsg),
            _ => null,
        };
        if (target == null) return null;
        try { return (Msg?)JsonSerializer.Deserialize(utf8, target, Json); }
        catch (JsonException e) { bad = e.Message; return null; }
    }

    static string ReadType(ReadOnlySpan<byte> utf8)
    {
        var r = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 16 });
        string? type = null;
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException("not an object");
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            bool isType = r.ValueTextEquals("t"u8);
            r.Read();
            if (isType)
            {
                if (r.TokenType != JsonTokenType.String) throw new JsonException("t is not text");
                try { type = r.GetString(); }
                catch (InvalidOperationException e) { throw new JsonException("t is not valid text", e); }
            }
            else r.Skip();
        }
        // Reads to the end, so that damaged text behind the type is noticed.
        if (r.TokenType != JsonTokenType.EndObject || r.Read()) throw new JsonException("damaged object");
        return type ?? throw new JsonException("no type");
    }

    public static Announcement? ReadAnnouncement(ReadOnlySpan<byte> utf8)
    {
        try { return (Announcement?)JsonSerializer.Deserialize(utf8, typeof(Announcement), Json); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; } // foreign traffic on the port is normal
    }

    public static string Name(VideoCodec c) => c switch { VideoCodec.Hevc => "hevc", VideoCodec.Av1 => "av1", _ => "h264" };
    public static VideoCodec? Codec(string? s) => s switch { "h264" => VideoCodec.H264, "hevc" => VideoCodec.Hevc, "av1" => VideoCodec.Av1, _ => null };
    public static string Name(DeviceKind k) => k switch { DeviceKind.Laptop => "laptop", DeviceKind.Phone => "phone", DeviceKind.Tablet => "tablet", _ => "pc" };
    public static DeviceKind Kind(string? s) => s switch { "laptop" => DeviceKind.Laptop, "phone" => DeviceKind.Phone, "tablet" => DeviceKind.Tablet, _ => DeviceKind.Pc };

    /// <summary>Exactly the given number of bytes, or null.</summary>
    public static byte[]? Base64(string? s, int length)
    {
        if (s == null || s.Length > length * 2 + 4) return null;
        var bytes = new byte[length + 3];
        return Convert.TryFromBase64String(s, bytes, out int n) && n == length ? bytes[..length] : null;
    }

    public static List<DisplayInfo> CleanDisplays(List<DisplayInfo>? list)
    {
        var result = new List<DisplayInfo>();
        foreach (var d in list ?? [])
        {
            if (d == null || string.IsNullOrEmpty(d.Id) || d.Id.Length > 256 || result.Count == 32) continue;
            result.Add(d with { Name = TextRules.Clean(d.Name, 64, "显示器"), Width = Math.Clamp(d.Width, 0, 16384), Height = Math.Clamp(d.Height, 0, 16384) });
        }
        return result;
    }
}
