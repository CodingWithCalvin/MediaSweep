using System.Text.Json;

namespace MediaSweep;

public sealed record MoveFile(string Path, long Size, long MTimeTicks);
public sealed record MoveEntry(string From, string To, long Size, long MTimeTicks, bool Restored = false);
public sealed record MoveBatch(string Id, DateTimeOffset Created, string Destination, string Manifest,
    List<MoveEntry> Entries, List<string> Errors);

/// <summary>Only accepts files from a saved scan. Undo uses the private journal, never the exported manifest.</summary>
public static class MoveService
{
    private sealed record Journal(MoveBatch Batch, bool Moving = false, bool Restoring = false);

    public static List<MoveEntry> Preview(IReadOnlyList<MoveFile> files, string destination) =>
        Plan(files, destination).Entries;

    public static MoveBatch Move(IReadOnlyList<MoveFile> files, string destination, string runDirectory,
        IReadOnlyList<MoveEntry>? preview = null)
    {
        var batch = Plan(files, destination);
        if (preview is not null && !preview.SequenceEqual(batch.Entries))
            throw new IOException("The destination paths changed. Review the move again.");

        Directory.CreateDirectory(batch.Destination);
        var marker = Path.Combine(batch.Destination, FileScanner.QuarantineMarker);
        if (!File.Exists(marker))
        {
            using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            stream.Write("MediaSweep quarantine folder, excluded from scans.\n"u8);
        }
        return Transfer(runDirectory, batch, undo: false);
    }

    private static MoveBatch Plan(IReadOnlyList<MoveFile> files, string destination)
    {
        if (files.Count == 0) throw new ArgumentException("Select files to move.");
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException("Enter the full path of a dedicated quarantine folder.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Path.GetDirectoryName(root) is null || files.Any(f => Inside(root, f.Path)))
            throw new ArgumentException("Choose a quarantine folder outside the selected files' locations.");

        CheckDirectories(root);
        var marker = Path.Combine(root, FileScanner.QuarantineMarker);
        if (File.Exists(root) || (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() &&
            (!File.Exists(marker) || new FileInfo(marker).LinkTarget is not null)))
            throw new ArgumentException("Choose a new, empty or existing MediaSweep quarantine folder.");

        var id = Guid.NewGuid().ToString("N");
        var batch = new MoveBatch(id, DateTimeOffset.UtcNow, root, Path.Combine(root, $"manifest-{id}.json"), [], []);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var planned = new HashSet<string>(comparer);
        foreach (var file in files.DistinctBy(f => f.Path, comparer))
        {
            if (!Path.IsPathFullyQualified(file.Path)) throw new ArgumentException("Invalid original path.");
            var path = Path.GetFullPath(Path.Combine(root, Quarantine.MirrorPath(file.Path)));
            if (!Inside(root, path)) throw new ArgumentException("Invalid quarantine path.");
            batch.Entries.Add(new(file.Path, Quarantine.UniqueDestination(path, planned), file.Size, file.MTimeTicks));
        }
        return batch;
    }

    public static MoveBatch Undo(string runDirectory, string batchId)
    {
        if (!Guid.TryParseExact(batchId, "N", out var id)) throw new ArgumentException("Invalid move ID.");
        var path = Path.Combine(runDirectory, "moves", $"{id:N}.json");
        if (!File.Exists(path)) throw new ArgumentException("Move history not found.");
        var batch = Read(path);
        return Transfer(runDirectory, batch with { Errors = [] }, undo: true);
    }

    public static List<MoveBatch> History(string runDirectory)
    {
        var folder = Path.Combine(runDirectory, "moves");
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json").Select(Read).OrderByDescending(m => m.Created).ToList();
    }

    private static MoveBatch Transfer(string runDirectory, MoveBatch batch, bool undo)
    {
        // Record every intended destination before touching media, even on a cross-volume move.
        Save(runDirectory, new Journal(batch, Moving: !undo, Restoring: undo));
        var result = batch with { Entries = [] };
        foreach (var entry in batch.Entries)
        {
            if (entry.Restored)
            {
                result.Entries.Add(entry);
                continue;
            }

            var source = undo ? entry.To : entry.From;
            var target = undo ? entry.From : entry.To;
            try
            {
                var parent = Path.GetDirectoryName(target)!;
                CheckDirectories(parent);
                CheckDirectories(Path.GetDirectoryName(source)!);
                if (Path.Exists(target) || new FileInfo(target).LinkTarget is not null)
                    throw new IOException($"The destination is occupied. Nothing overwritten at {target}.");
                if (!Matches(source, entry))
                    throw new IOException("File missing, changed or linked. Left untouched.");
                Directory.CreateDirectory(parent);
                File.Move(source, target);
                result.Entries.Add(entry with { Restored = undo });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                result.Errors.Add($"{source} — {e.Message}");
                if (undo) result.Entries.Add(entry); // A later undo can retry this entry.
            }
        }

        if (!undo)
        {
            try
            {
                using var stream = new FileStream(batch.Manifest, FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(stream, result.Entries.Select(e => new { e.From, e.To }));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                result.Errors.Add($"Could not write the CLI manifest. Use Undo in MediaSweep. {e.Message}");
            }
        }
        Save(runDirectory, new Journal(result));
        return result;
    }

    private static bool Matches(string path, MoveEntry entry)
    {
        var file = new FileInfo(path);
        return file.Exists && file.LinkTarget is null && file.Length == entry.Size &&
               file.LastWriteTimeUtc.Ticks == entry.MTimeTicks;
    }

    private static bool Inside(string root, string path) => path.StartsWith(root + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void CheckDirectories(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (dir.LinkTarget is not null) throw new IOException($"Cannot move files through a link: {dir.FullName}");
    }

    private static void Save(string runDirectory, Journal journal)
    {
        var folder = Directory.CreateDirectory(Path.Combine(runDirectory, "moves"));
        var path = Path.Combine(folder.FullName, journal.Batch.Id + ".json");
        var temporary = Path.Combine(folder.FullName, Path.GetRandomFileName());
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, journal);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static MoveBatch Read(string path)
    {
        using var stream = File.OpenRead(path);
        var journal = JsonSerializer.Deserialize<Journal>(stream) ?? throw new JsonException("Invalid move history.");
        var batch = journal.Batch;
        if (batch.Id != Path.GetFileNameWithoutExtension(path)) throw new JsonException("Move ID mismatch.");
        if (!journal.Moving && !journal.Restoring) return batch;

        // An unexpected shutdown may have left only the plan. Infer completed moves conservatively.
        batch.Errors.Add("The operation was interrupted. Check the original and quarantine folders.");
        if (journal.Moving) batch.Entries.RemoveAll(e => File.Exists(e.From) || !Matches(e.To, e));
        if (journal.Restoring)
        {
            for (int i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (!entry.Restored && !File.Exists(entry.To) && Matches(entry.From, entry))
                    batch.Entries[i] = entry with { Restored = true };
            }
        }
        return batch;
    }
}
