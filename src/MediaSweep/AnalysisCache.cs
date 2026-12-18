using System.Text.Json;

namespace MediaSweep;

/// <summary>Optional per-scan storage for incremental updates. Record may run concurrently with Save.</summary>
public interface IAnalysisStorage
{
    IEnumerable<MediaInfo> Read(IReadOnlyList<string> roots, CancellationToken ct);
    void Record(MediaInfo entry);
    void Remove(string path);
    void Save();
}

/// <summary>
/// Cache of per-file analysis keyed by full path and invalidated by size + modified time,
/// so a second run over 50k photos only touches what changed.
/// </summary>
public sealed class AnalysisCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _path;
    private readonly IAnalysisStorage? _storage;
    private readonly Dictionary<string, MediaInfo> _entries;
    private readonly Lock _gate = new();

    private AnalysisCache(string path, Dictionary<string, MediaInfo> entries, IAnalysisStorage? storage)
    {
        _path = path;
        _entries = entries;
        _storage = storage;
    }

    public int Count => _entries.Count;

    public static AnalysisCache Load(string path) => Load(path, null, [], default);

    internal static AnalysisCache Load(string path, IAnalysisStorage? storage, IReadOnlyList<string> roots, CancellationToken ct)
    {
        var entries = new Dictionary<string, MediaInfo>(StringComparer.OrdinalIgnoreCase);
        if (storage is not null)
        {
            foreach (var m in storage.Read(roots, ct)) entries[m.Path] = m;
        }
        else if (File.Exists(path))
        {
            try
            {
                using var fs = File.OpenRead(path);
                var list = JsonSerializer.Deserialize<List<MediaInfo>>(fs, JsonOptions) ?? [];
                foreach (var m in list) entries[m.Path] = m;
            }
            catch (JsonException)
            {
                Console.Error.WriteLine($"warning: cache file {path} is unreadable and will be rebuilt.");
            }
        }

        return new AnalysisCache(path, entries, storage);
    }

    /// <summary>Returns the cached entry when the file is unchanged, otherwise a fresh one.</summary>
    public MediaInfo GetOrCreate(ScannedFile f)
    {
        lock (_gate)
        {
            // A read can succeed after a drive or cloud file recovers without a timestamp change.
            if (_entries.TryGetValue(f.Path, out var m) && m.Error is null &&
                m.Size == f.Size && m.MTimeTicks == f.MTimeTicks && m.Version == MediaInfo.CurrentVersion && m.Kind == f.Kind)
            {
                return m;
            }

            m = new MediaInfo { Path = f.Path, Kind = f.Kind, Size = f.Size, MTimeTicks = f.MTimeTicks };
            _entries[f.Path] = m;
            // The analysis and hashing workers record actual results. Queuing a JSON snapshot
            // of every empty record here would make the first checkpoint scale with the library.
            return m;
        }
    }

    /// <summary>Drops entries for files that weren't seen in this scan of the same roots.</summary>
    public void Prune(IEnumerable<string> roots, HashSet<string> seenPaths, CancellationToken ct = default)
    {
        var prefixes = roots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToList();
        lock (_gate)
        {
            foreach (var key in _entries.Keys.ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (!seenPaths.Contains(key) && prefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    _entries.Remove(key);
                    _storage?.Remove(key);
                }
            }
        }
    }

    public void Save()
    {
        if (_storage is not null)
        {
            _storage.Save();
            return;
        }

        List<MediaInfo> snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToList();
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        using (var fs = File.Create(tmp))
        {
            JsonSerializer.Serialize(fs, snapshot, JsonOptions);
        }

        File.Move(tmp, _path, overwrite: true);
    }
}
