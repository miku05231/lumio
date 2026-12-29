using System.Text.Json.Serialization;

namespace Lumio.Core;

sealed class TrustedDevice
{
    public string Fingerprint { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Name given by the user here; wins over Name.</summary>
    public string? Alias { get; set; }
    public DeviceKind Kind { get; set; }
    public string Os { get; set; } = "";
    public string? Mac { get; set; }
    public string? Address { get; set; }
    public int Port { get; set; }
    public DateTimeOffset PairedAt { get; set; }
    public DateTimeOffset LastSeen { get; set; }

    [JsonIgnore] public string Id { get; set; } = "";
    [JsonIgnore] public string ShownName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias;

    public TrustedDevice Copy() => (TrustedDevice)MemberwiseClone();
}

sealed class TrustFile
{
    public int Version { get; set; } = 1;
    public List<TrustedDevice> Devices { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TrustFile))]
[JsonSerializable(typeof(LumioSettings))]
[JsonSerializable(typeof(PartFile))]
sealed partial class StoreJson : JsonSerializerContext;

/// <summary>Paired devices by full fingerprint.</summary>
sealed class TrustStore
{
    readonly object _gate = new();
    readonly string _path;
    readonly ILog _log;
    readonly Dictionary<string, TrustedDevice> _devices = new(StringComparer.Ordinal);

    public TrustStore(string folder, ILog log)
    {
        _path = Path.Combine(folder, "trust.json");
        _log = log;
        foreach (var d in AtomicFile.ReadJson(_path, StoreJson.Default.TrustFile, log)?.Devices ?? [])
        {
            if (d == null || DeviceIds.ParseFingerprint(d.Fingerprint) is not { } raw)
            {
                log.Warn("trust", "entry without a valid fingerprint ignored");
                continue;
            }
            d.Id = DeviceIds.FromFingerprint(raw);
            d.Name = TextRules.Clean(d.Name, 64, d.Id);
            _devices[d.Fingerprint] = d;
        }
    }

    public bool IsTrusted(string fingerprint) { lock (_gate) return _devices.ContainsKey(fingerprint); }

    public TrustedDevice? Get(string fingerprint) { lock (_gate) return _devices.GetValueOrDefault(fingerprint)?.Copy(); }

    public TrustedDevice? FindById(string id)
    {
        lock (_gate)
            return _devices.Values.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Copy();
    }

    public List<TrustedDevice> All() { lock (_gate) return _devices.Values.Select(d => d.Copy()).ToList(); }

    /// <summary>Adds the device, or updates its facts while keeping the user's own name for it.</summary>
    public void Add(TrustedDevice device)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(device.Fingerprint, out var old))
            {
                device.Alias ??= old.Alias;
                device.Mac ??= old.Mac;
                device.Address ??= old.Address;
                if (device.Port == 0) device.Port = old.Port;
            }
            device.Id = DeviceIds.FromFingerprint(DeviceIds.ParseFingerprint(device.Fingerprint) ?? throw new ArgumentException("bad fingerprint"));
            _devices[device.Fingerprint] = device;
            Save();
        }
    }

    public bool Remove(string fingerprint)
    {
        lock (_gate)
        {
            if (!_devices.Remove(fingerprint)) return false;
            Save();
            return true;
        }
    }

    /// <summary>Applies the change to a trusted device; saves only when the callback reports a lasting change.</summary>
    public void Update(string fingerprint, Func<TrustedDevice, bool> change)
    {
        lock (_gate)
            if (_devices.TryGetValue(fingerprint, out var d) && change(d)) Save();
    }

    void Save()
    {
        try { AtomicFile.WriteJson(_path, new TrustFile { Devices = [.. _devices.Values] }, StoreJson.Default.TrustFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Error("trust", "paired devices could not be saved; they stay valid until the app closes", e);
        }
    }
}

sealed class SettingsStore(string folder, ILog log)
{
    readonly string _path = Path.Combine(folder, "settings.json");

    public LumioSettings Load()
    {
        var s = AtomicFile.ReadJson(_path, StoreJson.Default.LumioSettings, log) ?? new LumioSettings();
        s.DeviceName = TextRules.Clean(s.DeviceName, 64, Environment.MachineName);
        s.Theme ??= "system";
        s.DownloadFolder ??= "";
        s.Resolution ??= "native";
        s.Codec ??= "auto";
        s.Scale ??= "fit";
        return s;
    }

    public void Save(LumioSettings settings) => AtomicFile.WriteJson(_path, settings, StoreJson.Default.LumioSettings);
}
