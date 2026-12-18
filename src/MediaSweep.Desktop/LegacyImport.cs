using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal sealed partial class ScanDatabase
{
    private sealed record LegacyCorrection(string Path, long Size, long MTimeTicks);

    private static T ReadLegacy<T>(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Empty record.");
    }

    private static void ImportLegacy(SqliteConnection db, SqliteTransaction tx, string root)
    {
        // Roll back a damaged file or run in isolation. Database failures such as a full
        // disk must instead abort the entire upgrade, leaving user_version unchanged.
        void Import(string source, Action<string> read)
        {
            tx.Save("legacy");
            try { read(source); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or SqliteException { SqliteErrorCode: 19 })
            {
                tx.Rollback("legacy");
                using var error = Sql(db, tx, "INSERT INTO import_errors(source,message) VALUES($file,$error)",
                    ("$file", source), ("$error", ex.Message));
                error.ExecuteNonQuery();
            }
            tx.Release("legacy");
        }

        void IfPresent(string name, Action<string> read)
        {
            var path = Path.Combine(root, name);
            if (File.Exists(path)) Import(path, read);
        }

        IfPresent("settings.json", path => SavePreferences(db, tx, ReadLegacy<Preferences>(path)));
        IfPresent("not-junk.json", path =>
        {
            using var insert = Sql(db, tx, InsertNotJunk, ("$path", ""), ("$size", 0L), ("$mtime", 0L));
            foreach (var file in ReadLegacy<LegacyCorrection[]>(path))
            {
                if (file is null || string.IsNullOrWhiteSpace(file.Path))
                    throw new InvalidDataException("Invalid review correction.");
                insert.Parameters["$path"].Value = file.Path.ToUpperInvariant();
                insert.Parameters["$size"].Value = file.Size;
                insert.Parameters["$mtime"].Value = file.MTimeTicks;
                insert.ExecuteNonQuery();
            }
        });
        IfPresent("cache.json", path => ImportAnalysis(db, tx, path));
        IfPresent("vision-cache.json", path => SaveFindings(db, tx, ReadLegacy<Dictionary<string, VisionFinding>>(path)));

        var runs = new DirectoryInfo(Path.Combine(root, "runs"));
        if (!runs.Exists) return;
        foreach (var folder in runs.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(folder.Name, "N", out _) || folder.LinkTarget is not null) continue;
            Import(folder.FullName, path =>
            {
                var run = ReadLegacy<Run>(Path.Combine(path, "run.json"));
                if (run.Id != folder.Name) throw new InvalidDataException("Scan ID mismatch.");
                SaveRun(db, tx, run);
                if (run.Ready)
                {
                    var report = ReadLegacy<ReportDto>(Path.Combine(path, "review.json"));
                    SaveReport(db, tx, run.Id, report);
                    var selected = Path.Combine(path, "selection.json");
                    if (File.Exists(selected))
                        SaveSelection(db, tx, run.Id, ReadLegacy<int[]>(selected).Where(id => (uint)id < report.Files.Count).Distinct());
                }
                ImportMoves(db, tx, run.Id, path);
            });
        }
    }
}
