using System.Text.Json;

namespace MediaSweep;

/// <summary>
/// JSON cache of per-file analysis keyed by full path and invalidated by size + modified time,
/// so a second run over 50k photos only touches what changed.
/// </summary>
public sealed class AnalysisCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _path;
    private readonly Dictionary<string, MediaInfo> _entries;
    private readonly Lock _gate = new();

    private AnalysisCache(string path, Dictionary<string, MediaInfo> entries)
    {
        _path = path;
        _entries = entries;
    }

    public int Count => _entries.Count;

    public static AnalysisCache Load(string path)
    {
        var entries = new Dictionary<string, MediaInfo>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path))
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

        return new AnalysisCache(path, entries);
    }

    /// <summary>Returns the cached entry when the file is unchanged, otherwise a fresh one.</summary>
    public MediaInfo GetOrCreate(ScannedFile f)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(f.Path, out var m) &&
                m.Size == f.Size && m.MTimeTicks == f.MTimeTicks && m.Version == MediaInfo.CurrentVersion && m.Kind == f.Kind)
            {
                return m;
            }

            m = new MediaInfo { Path = f.Path, Kind = f.Kind, Size = f.Size, MTimeTicks = f.MTimeTicks };
            _entries[f.Path] = m;
            return m;
        }
    }

    /// <summary>Drops entries for files that weren't seen in this scan of the same roots.</summary>
    public void Prune(IEnumerable<string> roots, HashSet<string> seenPaths)
    {
        var prefixes = roots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToList();
        lock (_gate)
        {
            foreach (var key in _entries.Keys.ToList())
            {
                if (!seenPaths.Contains(key) && prefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    _entries.Remove(key);
                }
            }
        }
    }

    public void Save()
    {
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
