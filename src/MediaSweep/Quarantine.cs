using System.Text.Json;

namespace MediaSweep;

/// <summary>
/// Moves selected files into a quarantine folder (mirroring their original paths) and writes a manifest
/// so <c>mediasweep undo</c> can put everything back. Nothing is ever deleted.
/// </summary>
public static class Quarantine
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static int Run(string selectionFile, string toDir, bool dryRun)
    {
        if (!File.Exists(selectionFile))
        {
            Console.Error.WriteLine($"error: selection file not found: {selectionFile}");
            return 2;
        }

        var root = Path.GetFullPath(toDir);
        var paths = File.ReadAllLines(selectionFile)
            .Select(l => l.Trim().Trim('"'))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (paths.Count == 0)
        {
            Console.WriteLine("Selection file is empty; nothing to do.");
            return 0;
        }

        if (paths.Any(p => p.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("error: some selected files are already inside the quarantine folder.");
            return 2;
        }

        if (!dryRun)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, FileScanner.QuarantineMarker), "MediaSweep quarantine folder; excluded from scans.\n");
        }

        var moved = new List<MoveRecord>();
        int missing = 0, failed = 0;
        long bytes = 0;
        foreach (var src in paths)
        {
            if (!File.Exists(src))
            {
                missing++;
                Console.WriteLine($"  missing, skipped: {src}");
                continue;
            }

            var dest = UniqueDestination(Path.Combine(root, MirrorPath(src)));
            if (dryRun)
            {
                Console.WriteLine($"  would move: {src}");
                continue;
            }

            try
            {
                long size = new FileInfo(src).Length;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(src, dest);
                moved.Add(new MoveRecord(src, dest));
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
                Console.Error.WriteLine($"  failed: {src}: {e.Message}");
            }
        }

        if (dryRun)
        {
            Console.WriteLine($"Dry run: {paths.Count - missing:N0} files would be moved to {root}.");
            return 0;
        }

        var manifest = Path.Combine(root, $"manifest-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(moved, Json));

        Console.WriteLine($"Moved {moved.Count:N0} files ({ScanCommand.FormatBytes(bytes)}) to {root}");
        if (missing > 0) Console.WriteLine($"  {missing:N0} were already gone");
        if (failed > 0) Console.WriteLine($"  {failed:N0} could not be moved (see errors above)");
        Console.WriteLine($"Undo with: mediasweep undo \"{manifest}\"");
        Console.WriteLine("When you're happy, delete the quarantine folder yourself (or keep it as a backup).");
        return failed > 0 ? 1 : 0;
    }

    public static int Undo(string manifestFile, bool dryRun)
    {
        if (!File.Exists(manifestFile))
        {
            Console.Error.WriteLine($"error: manifest not found: {manifestFile}");
            return 2;
        }

        var moves = JsonSerializer.Deserialize<List<MoveRecord>>(File.ReadAllText(manifestFile)) ?? [];
        int restored = 0, skipped = 0;
        foreach (var m in moves)
        {
            if (!File.Exists(m.To))
            {
                skipped++;
                Console.WriteLine($"  not in quarantine anymore: {m.To}");
                continue;
            }

            if (File.Exists(m.From))
            {
                skipped++;
                Console.WriteLine($"  original location is occupied, left in quarantine: {m.From}");
                continue;
            }

            if (dryRun)
            {
                Console.WriteLine($"  would restore: {m.From}");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(m.From)!);
            File.Move(m.To, m.From);
            restored++;
        }

        Console.WriteLine(dryRun ? $"Dry run: {moves.Count - skipped:N0} files would be restored." : $"Restored {restored:N0} files.");
        return skipped > 0 ? 1 : 0;
    }

    /// <summary>C:\Users\me\Pictures\a.jpg → C\Users\me\Pictures\a.jpg ; \\nas\photos\a.jpg → UNC\nas\photos\a.jpg</summary>
    internal static string MirrorPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? "";
        var rest = fullPath[root.Length..].TrimStart('\\', '/');
        string prefix;
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            prefix = Path.Combine("UNC", root.Trim('\\').Replace('\\', Path.DirectorySeparatorChar));
        }
        else
        {
            prefix = root.TrimEnd('\\', '/').TrimEnd(':');
        }

        return string.IsNullOrEmpty(prefix) ? rest : Path.Combine(prefix, rest);
    }

    internal static string UniqueDestination(string dest, ISet<string>? planned = null)
    {
        bool Available(string path) => !Path.Exists(path) && (planned is null || planned.Add(path));
        if (Available(dest)) return dest;
        var dir = Path.GetDirectoryName(dest)!;
        var stem = Path.GetFileNameWithoutExtension(dest);
        var ext = Path.GetExtension(dest);
        for (int i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (Available(candidate)) return candidate;
        }
    }

    private sealed record MoveRecord(string From, string To);
}
