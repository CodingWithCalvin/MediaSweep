using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaSweep;

/// <summary>Writes an HTML review page referencing the original files and a CSV of scan results.</summary>
public static class ReportWriter
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // The desktop history includes every file (including Live Photo companions) and its
    // original timestamp. Keep standalone HTML limited to the files that need review.
    public static ReportDto CreateData(ScanResults r, ScanOptions o, bool includeAll = false)
    {
        var ids = new Dictionary<MediaInfo, int>(ReferenceEqualityComparer.Instance);
        var files = new List<MediaInfo>();
        int Id(MediaInfo m)
        {
            if (!ids.TryGetValue(m, out var id))
            {
                id = files.Count;
                ids[m] = id;
                files.Add(m);
            }

            return id;
        }

        var exact = r.Exact.Select(g => new GroupDto(Id(g.Keep), g.Items.Select(i => new MemberDto(Id(i), null, null)).ToList(), g.Wasted)).ToList();
        var similar = r.SimilarPhotos.Select(g => new GroupDto(Id(g.Keep), g.Items.Select(i => new MemberDto(Id(i.Item), i.Distance, i.ColorDistance)).ToList(), 0)).ToList();
        var videos = r.SimilarVideos.Select(g => new GroupDto(Id(g.Keep), g.Items.Select(i => new MemberDto(Id(i.Item), i.Distance, i.ColorDistance)).ToList(), 0)).ToList();
        // Desktop history retains the original scores for undo. A standalone report captures
        // the decisions in force at scan time, including companions outside its visible tiles.
        bool Resolved(MediaInfo m) => !includeAll && m.ReviewResolved;
        var junk = r.Junk.Where(m => !Resolved(m)).Select(Id).ToList();
        var errors = r.Errors.Select(e => new ErrorDto(e.Path, e.Error!)).ToList();
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in r.All)
        {
            if (Resolved(m) || (!includeAll && m.Error is not null))
            {
                protectedPaths.Add(m.Path);
                if (m.LivePhotoImage is { } image) protectedPaths.Add(image);
                if (m.LivePhotoVideo is { } video) protectedPaths.Add(video);
            }
            else if (includeAll || m.Review is { Flagged: true }) Id(m);
        }

        bool Protected(MediaInfo m) => protectedPaths.Count > 0 && (protectedPaths.Contains(m.Path) ||
            m.LivePhotoVideo is { } clip && protectedPaths.Contains(clip) ||
            m.LivePhotoImage is { } photo && protectedPaths.Contains(photo));

        var dtos = files.Select((m, i) => new FileDto(
            Id: i,
            Path: m.Path,
            Name: Path.GetFileName(m.Path),
            Dir: Path.GetDirectoryName(m.Path) ?? "",
            Url: includeAll ? null : OriginalFileUrl(m.Path),
            Kind: m.Kind == MediaKind.Image ? "image" : "video",
            Size: m.Size,
            W: m.Width,
            H: m.Height,
            Taken: (m.TakenAt ?? m.Modified.ToLocalTime()).ToString("yyyy-MM-dd HH:mm"),
            Dur: Math.Round(m.DurationSec, 1),
            Sharp: m.Kind == MediaKind.Image ? m.Quality?.Sharpness : null,
            Junk: Resolved(m) ? 0 : m.Junk?.Score ?? 0,
            Reasons: Resolved(m) ? [] : m.Junk?.Reasons ?? [],
            Companion: m.Kind == MediaKind.Image ? m.LivePhotoVideo : null,
            Live: m.LivePhotoImage is not null || m.LivePhotoVideo is not null,
            MTimeTicks: includeAll ? m.MTimeTicks : null,
            Review: Resolved(m) ? null : m.Review) { MoveProtected = Protected(m) }).ToList();

        var all = r.All;
        return new ReportDto(
            Generated: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Roots: o.Roots.Select(Path.GetFullPath).ToList(),
            Settings: new SettingsDto(o.Similarity, ScanCommand.NearIdentical, ScanCommand.NearIdenticalColor, o.JunkThreshold),
            Stats: new StatsDto(
                Photos: all.Count(m => m.Kind == MediaKind.Image),
                Videos: all.Count(m => m.Kind == MediaKind.Video),
                Bytes: all.Sum(m => m.Size),
                Wasted: r.Exact.Sum(g => g.Wasted),
                SkippedCloudOnly: r.SkippedCloudOnly,
                VideosAnalyzed: r.VideosAnalyzed),
            Files: dtos,
            Exact: exact,
            Similar: similar,
            Videos: videos,
            Junk: junk,
            Errors: errors);
    }

    public static async Task<string> WriteAsync(ScanResults r, ScanOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(Path.Combine(o.OutDir, "report.html"));
        await WriteHtmlAsync(CreateData(r, o), path, ct);
        await WriteCsvAsync(r.All, Path.Combine(o.OutDir, "analysis.csv"), ct);
        return path;
    }

    private static StreamWriter OpenWriter(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, useAsync: true),
            Encoding.UTF8, 16 * 1024);

    private static async Task WriteHtmlAsync(ReportDto data, string path, CancellationToken ct)
    {
        const string marker = "__MEDIASWEEP_DATA__";
        var template = LoadTemplate();
        int split = template.IndexOf(marker, StringComparison.Ordinal);
        if (split < 0) throw new InvalidOperationException("Report template is missing the data placeholder.");

        ct.ThrowIfCancellationRequested();
        await using var writer = OpenWriter(path);
        await writer.WriteAsync(template.AsMemory(0, split), ct);
        // Flush the UTF-8 BOM and prefix before streaming script-safe JSON into the same file.
        await writer.FlushAsync(ct);
        await JsonSerializer.SerializeAsync(writer.BaseStream, data, Json, ct);
        await writer.WriteAsync(template.AsMemory(split + marker.Length), ct);
        await writer.FlushAsync(ct);
    }

    /// <summary>Raw measurements for every file, for spreadsheet digging and threshold tuning.</summary>
    private static async Task WriteCsvAsync(List<MediaInfo> all, string path, CancellationToken ct)
    {
        static string Q(string? s) => s is null ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";
        static string N(double? d) => d?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "";

        ct.ThrowIfCancellationRequested();
        await using var writer = OpenWriter(path);
        var sb = new StringBuilder();
        bool hasReviews = all.Any(m => m.Review is not null);
        sb.Append("path,kind,size,width,height,taken,duration,junk_score,junk_reasons,sharpness,mean_luma,contrast,p01,p05,p95,p99,structure,texture_cv,motion_ratio,detail,damaged,full_hash,error");
        if (hasReviews) sb.Append(",local_model,model_flagged,model_reason");
        await writer.WriteLineAsync(sb, ct);
        foreach (var m in all.OrderBy(m => m.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            sb.Clear();
            // Videos: report the median frame so the columns stay comparable.
            var q = m.Quality ?? (m.Frames is { Length: > 0 } f ? f.OrderBy(x => x.Sharpness).ElementAt(f.Length / 2) : null);
            sb.AppendJoin(',',
                Q(m.Path), m.Kind.ToString().ToLowerInvariant(), m.Size, m.Width, m.Height,
                m.TakenAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "", N(m.DurationSec),
                N(m.Junk?.Score), Q(string.Join("; ", m.Junk?.Reasons ?? [])),
                N(q?.Sharpness), N(q?.MeanLuma), N(q?.Contrast), q?.P01, q?.P05, q?.P95, q?.P99, N(q?.Structure), N(q?.TextureCv), N(q?.MotionRatio), N(q?.Detail), m.Damaged ? "yes" : "",
                m.FullHash ?? "", Q(m.Error));
            if (hasReviews)
            {
                // Model text is untrusted. Keep it literal in spreadsheet programs.
                var reason = m.Review is { } review ? "Review: " + review.Reason : null;
                sb.Append(',').AppendJoin(',', Q(m.Review?.Model), m.Review?.Flagged.ToString() ?? "", Q(reason));
            }
            await writer.WriteLineAsync(sb, ct);
        }

        await writer.FlushAsync(ct);
    }

    // Encode each filename component as literal text, including names such as "Photo %41 #1.jpg".
    private static string OriginalFileUrl(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var prefix = new Uri(root, UriKind.Absolute).AbsoluteUri;
        if (!prefix.EndsWith('/')) prefix += "/";
        var segments = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return prefix + string.Join("/", segments.Select(Uri.EscapeDataString));
    }

    private static string LoadTemplate()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("report.html")
            ?? throw new InvalidOperationException("Report template missing from assembly.");
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    }

    public sealed record ReportDto(
        string Generated,
        List<string> Roots,
        SettingsDto Settings,
        StatsDto Stats,
        List<FileDto> Files,
        List<GroupDto> Exact,
        List<GroupDto> Similar,
        List<GroupDto> Videos,
        List<int> Junk,
        List<ErrorDto> Errors);

    public sealed record SettingsDto(int Similarity, int NearIdentical, double NearIdenticalColor, int JunkThreshold);

    public sealed record StatsDto(int Photos, int Videos, long Bytes, long Wasted, int SkippedCloudOnly, bool VideosAnalyzed);

    public sealed record FileDto(
        int Id,
        string Path,
        string Name,
        string Dir,
        string? Url,
        string Kind,
        long Size,
        int W,
        int H,
        string Taken,
        double Dur,
        double? Sharp,
        double Junk,
        IReadOnlyList<string> Reasons,
        string? Companion,
        bool Live,
        long? MTimeTicks,
        PhotoReview? Review)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool MoveProtected { get; init; }
    }

    public sealed record GroupDto(int Keep, List<MemberDto> Items, long Wasted);

    public sealed record MemberDto(int Id, int? Dist, double? Color);

    public sealed record ErrorDto(string Path, string Error);
}
