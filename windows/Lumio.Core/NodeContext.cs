using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Lumio.Core;

/// <summary>What host and viewer sessions share inside one node.</summary>
sealed class NodeContext : IDisposable
{
    public required LumioNodeOptions Options { get; init; }
    public required ILog Log { get; init; }
    public required DeviceIdentity Identity { get; init; }
    public required TrustStore Trust { get; init; }
    public required LumioSettings Settings { get; init; }
    public required ClipboardHub Clipboard { get; init; }
    public required PartIndex Parts { get; init; }
    public required IPowerActions Power { get; init; }
    public required Action<string> Notice { get; init; }
    public required Action<FileProgress> FileProgressed { get; init; }
    /// <summary>False when nobody is there to answer.</summary>
    public required Func<PairingRequest, bool> AskPairing { get; init; }
    public required Action DevicesChanged { get; init; }

    SslStreamCertificateContext? _certificate;
    public SslStreamCertificateContext Certificate =>
        _certificate ??= SslStreamCertificateContext.Create(Identity.Certificate, null, offline: true);

    public Timings Timings => Options.Timings;
    public DeviceKind Kind { get; } = HasBattery() ? DeviceKind.Laptop : DeviceKind.Pc;
    public string Os { get; } = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10";
    public string Name => TextRules.Clean(Settings.DeviceName, 64, Environment.MachineName);

    public string DownloadFolder
    {
        get
        {
            var chosen = Settings.DownloadFolder;
            if (!string.IsNullOrWhiteSpace(chosen) && Path.IsPathFullyQualified(chosen)) return chosen;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Lumio");
        }
    }

    public HelloMsg Hello(string purpose) => new()
    {
        Id = Identity.DeviceId, Name = Name, Kind = Wire.Name(Kind), Os = Os, AppVersion = Options.AppVersion, Purpose = purpose,
    };

    static bool HasBattery() => GetSystemPowerStatus(out var s) && s.BatteryFlag != 255 && (s.BatteryFlag & 128) == 0;

    [StructLayout(LayoutKind.Sequential)] struct PowerStatus { public byte AcLine, BatteryFlag, Percent, Saver; public uint Life, FullLife; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);

    public void Dispose()
    {
        Clipboard.Dispose();
        Identity.Dispose();
    }
}
