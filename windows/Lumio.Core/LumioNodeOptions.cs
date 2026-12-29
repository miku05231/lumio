using System.Net;

namespace Lumio.Core;

/// <summary>What the app provides to the core. Ports and address can be overridden for tests.</summary>
public sealed record LumioNodeOptions(
    string DataFolder,
    IMediaFactory Media,
    IDisplayService Displays,
    Func<IInputSink> InputSink,
    Func<IPrivacyScreen>? Privacy = null,
    IClipboardBridge? Clipboard = null)
{
    public const int DefaultDiscoveryPort = 47830, DefaultControlPort = 47831, DefaultMediaPort = 47832;

    /// <summary>Null uses WindowsPowerActions.</summary>
    public IPowerActions? Power { get; init; }
    /// <summary>Lets a viewer silence this computer's speakers while the stream keeps its sound. Null: not offered.</summary>
    public ISpeakerMute? SpeakerMute { get; init; }
    /// <summary>False when no virtual gamepad driver is installed. Null means pads work.</summary>
    public Func<bool>? GamepadAvailable { get; init; }
    /// <summary>Null writes DataFolder\logs\lumio.log.</summary>
    public ILog? Log { get; init; }
    public string AppVersion { get; init; } = typeof(LumioNodeOptions).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>0 switches discovery off.</summary>
    public int DiscoveryPort { get; init; } = DefaultDiscoveryPort;
    /// <summary>When this port is busy a free one is taken. 0 always takes a free one.</summary>
    public int ControlPort { get; init; } = DefaultControlPort;
    public int MediaPort { get; init; } = DefaultMediaPort;
    /// <summary>Address that the host listens on. Null listens on all IPv4 addresses.</summary>
    public IPAddress? ListenAddress { get; init; }

    /// <summary>More targets for discovery datagrams, for two nodes on one computer.</summary>
    internal IReadOnlyList<IPEndPoint> DiscoveryPeers { get; init; } = [];
    /// <summary>Test hook around outgoing media datagrams.</summary>
    internal DatagramTap? MediaTap { get; init; }
    internal Timings Timings { get; init; } = new();
}

/// <summary>Limits of PROTOCOL.md that tests shorten.</summary>
sealed record Timings
{
    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan FileSilence { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan Pairing { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan Hello { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan FirstPicture { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan[] Reconnect { get; init; } = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];
    public TimeSpan PairingBlock { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How long a viewer keeps a frame rate lowered by decoder overload before trying the user's rate again.</summary>
    public TimeSpan DecodeRetry { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The longest such quiet period after repeated failed tries.</summary>
    public TimeSpan DecodeRetryMax { get; init; } = TimeSpan.FromMinutes(5);
}
