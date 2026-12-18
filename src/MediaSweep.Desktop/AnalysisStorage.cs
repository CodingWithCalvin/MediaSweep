using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaSweep.Desktop;

internal sealed partial class ScanDatabase
{
    // Uppercase keys preserve case-insensitive Windows lookups without SQLite's ASCII-only NOCASE.
    // The original spelling stays in the payload, alongside the analysis version, size and timestamp.
    private const string AnalysisSchema = """
        CREATE TABLE IF NOT EXISTS analysis_cache (
            path TEXT PRIMARY KEY,
            data TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    public IAnalysisStorage LoadAnalysis() => new AnalysisStorage(this);

    private static void ImportAnalysis(SqliteConnection db, SqliteTransaction tx, string path)
    {
        using var input = File.OpenRead(path);
        var entries = JsonSerializer.Deserialize<List<MediaInfo>>(input) ?? throw new JsonException("Empty analysis cache.");
        using var insert = Sql(db, tx, "INSERT OR IGNORE INTO analysis_cache(path, data) VALUES ($path, $data)",
            ("$path", ""), ("$data", ""));
        insert.Prepare();
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Path) || !Path.IsPathFullyQualified(entry.Path))
                throw new JsonException("Invalid file path in the analysis cache.");
            insert.Parameters["$path"].Value = entry.Path.ToUpperInvariant();
            insert.Parameters["$data"].Value = JsonSerializer.Serialize(entry);
            insert.ExecuteNonQuery();
        }
    }

    private sealed class AnalysisStorage(ScanDatabase database) : IAnalysisStorage
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, string?> _pending = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<MediaInfo> Read(IReadOnlyList<string> roots, CancellationToken ct)
        {
            using var db = database.OpenConnection();
            var prefixes = roots.Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant()
                + Path.DirectorySeparatorChar).Order(StringComparer.Ordinal);
            string? previous = null;
            foreach (var prefix in prefixes)
            {
                ct.ThrowIfCancellationRequested();
                if (previous is not null && prefix.StartsWith(previous, StringComparison.Ordinal)) continue;
                previous = prefix;

                // An indexed prefix range handles literal '%' and '_' and skips unrelated libraries.
                var end = prefix[..^1] + (char)(Path.DirectorySeparatorChar + 1);
                using var command = Sql(db, null, "SELECT path, data FROM analysis_cache WHERE path >= $start AND path < $end",
                    ("$start", prefix), ("$end", end));
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var key = rows.GetString(0);
                    MediaInfo? entry;
                    try { entry = JsonSerializer.Deserialize<MediaInfo>(rows.GetString(1)); }
                    catch (JsonException) { entry = null; }
                    if (entry is null || !string.Equals(entry.Path, key, StringComparison.OrdinalIgnoreCase))
                    {
                        Remove(key);
                        continue;
                    }
                    yield return entry;
                }
            }
        }

        public void Record(MediaInfo entry)
        {
            // Snapshot on the worker before a later hashing stage can mutate this entry.
            var data = JsonSerializer.Serialize(entry);
            lock (_gate) _pending[entry.Path] = data;
        }

        public void Remove(string path)
        {
            lock (_gate) _pending[path] = null;
        }

        public void Save()
        {
            KeyValuePair<string, string?>[] batch;
            lock (_gate) batch = _pending.ToArray();
            if (batch.Length == 0) return;

            using var db = database.OpenConnection();
            using var tx = db.BeginTransaction();
            using var upsert = Sql(db, tx, """
                INSERT INTO analysis_cache(path, data) VALUES ($path, $data)
                ON CONFLICT(path) DO UPDATE SET data = excluded.data WHERE data <> excluded.data
                """, ("$path", ""), ("$data", ""));
            using var delete = Sql(db, tx, "DELETE FROM analysis_cache WHERE path = $path", ("$path", ""));
            upsert.Prepare();
            delete.Prepare();
            foreach (var (path, data) in batch)
            {
                var command = data is null ? delete : upsert;
                command.Parameters["$path"].Value = path.ToUpperInvariant();
                if (data is not null) command.Parameters["$data"].Value = data;
                command.ExecuteNonQuery();
            }
            tx.Commit();

            // Keep updates that arrived during the transaction and retry the whole batch on failure.
            lock (_gate)
            {
                foreach (var (path, data) in batch)
                    if (ReferenceEquals(_pending[path], data)) _pending.Remove(path);
            }
        }
    }
}
