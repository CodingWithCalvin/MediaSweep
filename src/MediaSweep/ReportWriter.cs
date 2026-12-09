using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MediaSweep;

/// <summary>Writes a self-contained HTML review page plus a thumbs/ folder.</summary>
public static class ReportWriter
{
    private const int ThumbSize = 320;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<string> WriteAsync(ScanResults r, ScanOptions o, VideoAnalyzer? video, CancellationToken ct)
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
        var junk = r.Junk.Select(Id).ToList();
        var errors = r.Errors.Select(e => new ErrorDto(e.Path, e.Error!)).ToList();

        var thumbsDir = Path.Combine(o.OutDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);
        var thumbs = await MakeThumbnailsAsync(files, thumbsDir, video, o.Threads, ct);

        var dtos = files.Select((m, i) => new FileDto(
            Id: i,
            Path: m.Path,
            Name: Path.GetFileName(m.Path),
            Dir: Path.GetDirectoryName(m.Path) ?? "",
            Url: new Uri(m.Path).AbsoluteUri,
            Kind: m.Kind == MediaKind.Image ? "image" : "video",
            Size: m.Size,
            W: m.Width,
            H: m.Height,
            Taken: (m.TakenAt ?? m.Modified.ToLocalTime()).ToString("yyyy-MM-dd HH:mm"),
            Dur: Math.Round(m.DurationSec, 1),
            Thumb: thumbs[i],
            Sharp: m.Kind == MediaKind.Image ? m.Quality?.Sharpness : null,
            Junk: m.Junk?.Score ?? 0,
            Reasons: m.Junk?.Reasons ?? [],
            Companion: m.Kind == MediaKind.Image ? m.LivePhotoVideo : null,
            Live: m.LivePhotoImage is not null || m.LivePhotoVideo is not null)).ToList();

        var all = r.All;
        var data = new ReportDto(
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

        var template = LoadTemplate();
        var json = JsonSerializer.Serialize(data, Json); // default encoder escapes <, >, & so it is safe inside <script>
        var html = template.Replace("__MEDIASWEEP_DATA__", json, StringComparison.Ordinal);
        var path = Path.GetFullPath(Path.Combine(o.OutDir, "report.html"));
        await File.WriteAllTextAsync(path, html, Encoding.UTF8, ct);
        await WriteCsvAsync(r.All, Path.Combine(o.OutDir, "analysis.csv"), ct);
        return path;
    }

    /// <summary>Raw measurements for every file, for spreadsheet digging and threshold tuning.</summary>
    private static async Task WriteCsvAsync(List<MediaInfo> all, string path, CancellationToken ct)
    {
        static string Q(string? s) => s is null ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";
        static string N(double? d) => d?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "";

        var sb = new StringBuilder();
        sb.AppendLine("path,kind,size,width,height,taken,duration,junk_score,junk_reasons,sharpness,mean_luma,contrast,p01,p05,p95,p99,structure,texture_cv,motion_ratio,detail,damaged,full_hash,error");
        foreach (var m in all.OrderBy(m => m.Path, StringComparer.OrdinalIgnoreCase))
        {
            // Videos: report the median frame so the columns stay comparable.
            var q = m.Quality ?? (m.Frames is { Length: > 0 } f ? f.OrderBy(x => x.Sharpness).ElementAt(f.Length / 2) : null);
            sb.AppendJoin(',',
                Q(m.Path), m.Kind.ToString().ToLowerInvariant(), m.Size, m.Width, m.Height,
                m.TakenAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "", N(m.DurationSec),
                N(m.Junk?.Score), Q(string.Join("; ", m.Junk?.Reasons ?? [])),
                N(q?.Sharpness), N(q?.MeanLuma), N(q?.Contrast), q?.P01, q?.P05, q?.P95, q?.P99, N(q?.Structure), N(q?.TextureCv), N(q?.MotionRatio), N(q?.Detail), m.Damaged ? "yes" : "",
                m.FullHash ?? "", Q(m.Error));
            sb.AppendLine();
        }

        await File.WriteAllTextAsync(path, sb.ToString(), Encoding.UTF8, ct);
    }

    private static async Task<string?[]> MakeThumbnailsAsync(List<MediaInfo> files, string dir, VideoAnalyzer? video, int threads, CancellationToken ct)
    {
        var result = new string?[files.Count];
        var todo = new List<int>();
        for (int i = 0; i < files.Count; i++)
        {
            var name = ThumbName(files[i]);
            result[i] = "thumbs/" + name;
            if (!File.Exists(Path.Combine(dir, name))) todo.Add(i);
        }

        if (todo.Count == 0) return result;

        using var bar = new ProgressBar("thumbnails", todo.Count);
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, async (i, token) =>
        {
            var m = files[i];
            var target = Path.Combine(dir, ThumbName(m));
            try
            {
                if (m.Kind == MediaKind.Image)
                {
                    ImageAnalyzer.WriteThumbnail(m.Path, target, ThumbSize);
                }
                else if (video is not null)
                {
                    await video.WriteThumbnailAsync(m.Path, m.DurationSec, target, ThumbSize, token);
                }
                else
                {
                    result[i] = null;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result[i] = null;
            }

            if (result[i] is not null && !File.Exists(target)) result[i] = null;
            bar.Tick();
        });

        return result;
    }

    private static string ThumbName(MediaInfo m)
    {
        var key = Encoding.UTF8.GetBytes($"{m.Path}|{m.Size}|{m.MTimeTicks}");
        return Convert.ToHexString(SHA1.HashData(key))[..20].ToLowerInvariant() + ".jpg";
    }

    private static string LoadTemplate()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("report.html")
            ?? throw new InvalidOperationException("Report template missing from assembly.");
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    }

    private sealed record ReportDto(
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

    private sealed record SettingsDto(int Similarity, int NearIdentical, double NearIdenticalColor, int JunkThreshold);

    private sealed record StatsDto(int Photos, int Videos, long Bytes, long Wasted, int SkippedCloudOnly, bool VideosAnalyzed);

    private sealed record FileDto(
        int Id,
        string Path,
        string Name,
        string Dir,
        string Url,
        string Kind,
        long Size,
        int W,
        int H,
        string Taken,
        double Dur,
        string? Thumb,
        double? Sharp,
        double Junk,
        IReadOnlyList<string> Reasons,
        string? Companion,
        bool Live);

    private sealed record GroupDto(int Keep, List<MemberDto> Items, long Wasted);

    private sealed record MemberDto(int Id, int? Dist, double? Color);

    private sealed record ErrorDto(string Path, string Error);
}
