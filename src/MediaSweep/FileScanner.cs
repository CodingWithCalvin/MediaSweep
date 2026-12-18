namespace MediaSweep;

public sealed record ScannedFile(string Path, MediaKind Kind, long Size, long MTimeTicks);

public sealed record ScanResult(List<ScannedFile> Files, int SkippedCloudOnly, int SkippedEmpty);

/// <summary>Walks folders and picks out photos/videos, skipping system folders, links and our own output.</summary>
public static class FileScanner
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp",
        ".heic", ".heif", ".avif",
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf", ".srw", ".pef",
    };

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".wmv", ".3gp", ".3g2", ".mts", ".m2ts",
        ".webm", ".mpg", ".mpeg", ".flv",
    };

    /// <summary>Marker files that identify MediaSweep's own report / quarantine folders.</summary>
    public const string ReportMarker = ".mediasweep-report";
    public const string QuarantineMarker = ".mediasweep-quarantine";

    private static readonly HashSet<string> SkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", "@eaDir", "#recycle", ".thumbnails", ".trash",
        ".Trashes", ".Spotlight-V100", ".fseventsd", "node_modules",
    };

    // Windows "cloud files" (OneDrive/Dropbox Files On-Demand). Reading one forces a download.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    public static ScanResult Scan(
        IEnumerable<string> roots,
        IReadOnlyCollection<string> excludes,
        bool includeVideos,
        bool includeCloudOnly,
        Action<int>? onProgress = null,
        CancellationToken ct = default)
    {
        var files = new List<ScannedFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cloud = 0, empty = 0;
        var stack = new Stack<DirectoryInfo>();
        foreach (var root in roots)
        {
            stack.Push(new DirectoryInfo(Path.GetFullPath(root)));
        }

        var dirOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.System,
            ReturnSpecialDirectories = false,
        };

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            if (!seen.Add(Path.TrimEndingDirectorySeparator(dir.FullName))) continue;

            if (File.Exists(Path.Combine(dir.FullName, ReportMarker)) ||
                File.Exists(Path.Combine(dir.FullName, QuarantineMarker)))
            {
                continue;
            }

            try
            {
                foreach (var entry in dir.EnumerateFileSystemInfos("*", dirOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsExcluded(entry.FullName, excludes)) continue;

                    if (entry is DirectoryInfo sub)
                    {
                        if (SkipDirNames.Contains(sub.Name) || sub.Name.StartsWith('.')) continue;
                        if (IsLink(sub)) continue;
                        stack.Push(sub);
                        continue;
                    }

                    if (entry is not FileInfo file) continue;

                    var ext = file.Extension;
                    MediaKind kind;
                    if (ImageExtensions.Contains(ext)) kind = MediaKind.Image;
                    else if (includeVideos && VideoExtensions.Contains(ext)) kind = MediaKind.Video;
                    else continue;

                    if (!includeCloudOnly && (file.Attributes & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0)
                    {
                        cloud++;
                        continue;
                    }

                    if (IsLink(file)) continue;
                    if (file.Length == 0)
                    {
                        empty++;
                        continue;
                    }

                    files.Add(new ScannedFile(file.FullName, kind, file.Length, file.LastWriteTimeUtc.Ticks));
                    if (files.Count % 500 == 0) onProgress?.Invoke(files.Count);
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                continue;
            }
        }

        return new ScanResult(files, cloud, empty);
    }

    // Symlinks and junctions can double-count originals. OneDrive placeholders can also be
    // reparse points, so check the target before skipping an entry.
    private static bool IsLink(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        try { return entry.LinkTarget is not null; }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return true; }
    }

    private static bool IsExcluded(string path, IReadOnlyCollection<string> excludes)
    {
        foreach (var ex in excludes)
        {
            if (string.IsNullOrWhiteSpace(ex)) continue;
            if (Path.IsPathRooted(ex))
            {
                var full = Path.GetFullPath(ex).TrimEnd(Path.DirectorySeparatorChar);
                if (path.Equals(full, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (path.Contains(ex, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
