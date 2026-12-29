namespace Lumio.Core;

sealed class PartEntry
{
    public string Path { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset Touched { get; set; }
}

sealed class PartFile
{
    public int Version { get; set; } = 1;
    public List<PartEntry> Parts { get; set; } = [];
}

/// <summary>Remembers which unfinished *.part file belongs to which offer, so that a transfer can go on later.</summary>
sealed class PartIndex
{
    static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    readonly object _gate = new();
    readonly string _path;
    readonly ILog _log;
    readonly List<PartEntry> _parts;
    readonly HashSet<PartEntry> _inUse = [];

    public PartIndex(string folder, ILog log)
    {
        _path = Path.Combine(folder, "transfers.json");
        _log = log;
        _parts = AtomicFile.ReadJson(_path, StoreJson.Default.PartFile, log)?.Parts?.Where(p => p is { Path.Length: > 0 }).ToList() ?? [];
        foreach (var p in _parts.Where(p => DateTimeOffset.Now - p.Touched > Keep).ToArray())
        {
            log.Guard("files", "deleting an old partial file", () => File.Delete(p.Path));
            _parts.Remove(p);
        }
    }

    /// <summary>An unfinished file for the same offer that nobody is writing now, or null.</summary>
    public PartEntry? Claim(string fingerprint, string name, long size)
    {
        lock (_gate)
        {
            var hit = _parts.FirstOrDefault(p => p.Fingerprint == fingerprint && p.Name == name && p.Size == size && !_inUse.Contains(p));
            if (hit == null) return null;
            if (!File.Exists(hit.Path)) { _parts.Remove(hit); Save(); return null; }
            _inUse.Add(hit);
            return hit;
        }
    }

    public PartEntry Add(string path, string fingerprint, string name, long size)
    {
        var p = new PartEntry { Path = path, Fingerprint = fingerprint, Name = name, Size = size, Touched = DateTimeOffset.Now };
        lock (_gate) { _parts.Add(p); _inUse.Add(p); Save(); }
        return p;
    }

    public void Release(PartEntry p, bool finished)
    {
        lock (_gate)
        {
            _inUse.Remove(p);
            if (finished) _parts.Remove(p); else p.Touched = DateTimeOffset.Now;
            Save();
        }
    }

    void Save()
    {
        try { AtomicFile.WriteJson(_path, new PartFile { Parts = _parts }, StoreJson.Default.PartFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Warn("files", "list of partial files not saved", e); }
    }
}
