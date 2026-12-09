using System.Diagnostics;

namespace MediaSweep;

public sealed record ScanOptions(
    IReadOnlyList<string> Roots,
    string OutDir,
    string CachePath,
    int Similarity,
    int JunkThreshold,
    int Threads,
    bool IncludeVideos,
    bool IncludeCloudOnly,
    IReadOnlyList<string> Excludes,
    string? FfmpegPath,
    bool OpenReport);

public sealed record ScanResults(
    List<MediaInfo> All,
    List<ExactGroup> Exact,
    List<SimilarGroup> SimilarPhotos,
    List<SimilarGroup> SimilarVideos,
    List<MediaInfo> Junk,
    List<MediaInfo> Errors,
    int SkippedCloudOnly,
    int SkippedEmpty,
    bool VideosAnalyzed);

/// <summary>scan → analyse (cached) → hash → group → score → report.</summary>
public static class ScanCommand
{
    /// <summary>Photos/videos at or below this fingerprint distance are treated as the same picture and pre-selected.</summary>
    public const int NearIdentical = 4;

    /// <summary>...and their colours must match this closely (re-saved/resized copies measure ~0-3; edits and filters more).</summary>
    public const double NearIdenticalColor = 8;

    public static async Task<int> RunAsync(ScanOptions o, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        foreach (var r in o.Roots)
        {
            if (!Directory.Exists(r))
            {
                Console.Error.WriteLine($"error: folder not found: {r}");
                return 2;
            }
        }

        Directory.CreateDirectory(o.OutDir);
        File.WriteAllText(Path.Combine(o.OutDir, FileScanner.ReportMarker), "MediaSweep report folder; excluded from scans.\n");

        Console.WriteLine($"Scanning {string.Join(", ", o.Roots)} ...");
        var excludes = o.Excludes.Append(Path.GetFullPath(o.OutDir)).ToList();
        var scan = FileScanner.Scan(o.Roots, excludes, o.IncludeVideos, o.IncludeCloudOnly,
            n => { if (!Console.IsOutputRedirected) Console.Write($"\r  found {n:N0} files..."); });
        if (!Console.IsOutputRedirected) Console.Write("\r".PadRight(40) + "\r");

        int imgCount = scan.Files.Count(f => f.Kind == MediaKind.Image);
        int vidCount = scan.Files.Count - imgCount;
        Console.WriteLine($"  {scan.Files.Count:N0} files: {imgCount:N0} photos, {vidCount:N0} videos");
        if (scan.SkippedCloudOnly > 0)
        {
            Console.WriteLine($"  skipped {scan.SkippedCloudOnly:N0} cloud-only files (not downloaded). Use --include-cloud-only to download and include them.");
        }

        var cache = AnalysisCache.Load(o.CachePath);
        var all = scan.Files.Select(cache.GetOrCreate).ToList();
        cache.Prune(o.Roots, all.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase));

        using var autosave = new Timer(_ => { try { cache.Save(); } catch (IOException) { } }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        try
        {
            await AnalyzeImagesAsync(all, o.Threads, ct);
            var videoAnalyzer = o.IncludeVideos ? VideoAnalyzer.TryCreate(o.FfmpegPath) : null;
            if (o.IncludeVideos && vidCount > 0 && videoAnalyzer is null)
            {
                Console.WriteLine("  ffmpeg not found: videos get exact-duplicate checks only. Install it with: winget install Gyan.FFmpeg");
            }

            if (videoAnalyzer is not null) await AnalyzeVideosAsync(all, videoAnalyzer, Math.Max(1, o.Threads / 2), ct);
            await HashCandidatesAsync(all, o.Threads, ct);

            var results = Evaluate(all, o, scan, videoAnalyzer is not null);
            cache.Save();

            Console.WriteLine("Writing report ...");
            var reportPath = await ReportWriter.WriteAsync(results, o, videoAnalyzer, ct);
            PrintSummary(results, o.JunkThreshold, reportPath, total.Elapsed);

            if (o.OpenReport)
            {
                Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            Console.WriteLine("Cancelled. Progress so far is cached; run the same command again to resume.");
            cache.Save();
            return 130;
        }
    }

    private static async Task AnalyzeImagesAsync(List<MediaInfo> all, int threads, CancellationToken ct)
    {
        var todo = all.Where(m => m.Kind == MediaKind.Image && !m.Analyzed && m.Error is null).ToList();
        if (todo.Count == 0)
        {
            Console.WriteLine("  photos: all up to date (cached)");
            return;
        }

        using var bar = new ProgressBar("analysing photos", todo.Count);
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, (m, _) =>
        {
            try
            {
                ImageAnalyzer.Analyze(m);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m.Error = Short(e);
            }

            bar.Tick();
            return ValueTask.CompletedTask;
        });
    }

    private static async Task AnalyzeVideosAsync(List<MediaInfo> all, VideoAnalyzer analyzer, int threads, CancellationToken ct)
    {
        var todo = all.Where(m => m.Kind == MediaKind.Video && !m.Analyzed && m.Error is null).ToList();
        if (todo.Count == 0)
        {
            if (all.Any(m => m.Kind == MediaKind.Video)) Console.WriteLine("  videos: all up to date (cached)");
            return;
        }

        using var bar = new ProgressBar("analysing videos", todo.Count);
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, async (m, token) =>
        {
            try
            {
                await analyzer.AnalyzeAsync(m, token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m.Error = Short(e);
            }

            bar.Tick();
        });
    }

    /// <summary>Only files that share a size with another file can be byte-identical, so only those get hashed.</summary>
    private static async Task HashCandidatesAsync(List<MediaInfo> all, int threads, CancellationToken ct)
    {
        var sameSize = all.GroupBy(m => m.Size).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        var needQuick = sameSize.Where(m => m.QuickHash is null).ToList();
        if (needQuick.Count > 0)
        {
            using var bar = new ProgressBar("checking same-size files", needQuick.Count);
            await Parallel.ForEachAsync(needQuick, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, 8), CancellationToken = ct }, (m, _) =>
            {
                try
                {
                    m.QuickHash = ContentHasher.QuickHash(m.Path, m.Size);
                    if (ContentHasher.QuickHashIsFull(m.Size)) m.FullHash = m.QuickHash;
                }
                catch (IOException e)
                {
                    m.Error ??= Short(e);
                }
                catch (UnauthorizedAccessException e)
                {
                    m.Error ??= Short(e);
                }

                bar.Tick();
                return ValueTask.CompletedTask;
            });
        }

        var needFull = sameSize.Where(m => m.QuickHash is not null)
            .GroupBy(m => m.QuickHash)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .Where(m => m.FullHash is null)
            .ToList();
        if (needFull.Count > 0)
        {
            using var bar = new ProgressBar("confirming duplicates", needFull.Count);
            await Parallel.ForEachAsync(needFull, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, 4), CancellationToken = ct }, (m, _) =>
            {
                try
                {
                    m.FullHash = ContentHasher.FullHash(m.Path);
                }
                catch (IOException e)
                {
                    m.Error ??= Short(e);
                }
                catch (UnauthorizedAccessException e)
                {
                    m.Error ??= Short(e);
                }

                bar.Tick();
                return ValueTask.CompletedTask;
            });
        }
    }

    public static ScanResults Evaluate(List<MediaInfo> all, ScanOptions o, ScanResult scan, bool videosAnalyzed)
    {
        LinkLivePhotos(all);
        foreach (var m in all) m.Junk = JunkScorer.Score(m);

        var exact = Grouper.ExactDuplicates(all);

        // Each exact-duplicate set is represented by its keeper in the visual comparison, so the
        // "similar" view doesn't repeat what the "exact" view already shows.
        var redundant = exact.SelectMany(g => g.Items.Where(i => !ReferenceEquals(i, g.Keep))).ToHashSet(ReferenceEqualityComparer.Instance);

        var photoCandidates = all.Where(m => m.Kind == MediaKind.Image && m.Analyzed && m.Quality is not null &&
                                             JunkScorer.UsableForMatching(m.Quality) && !redundant.Contains(m))
            .ToList();
        var similarPhotos = Grouper.SimilarImages(photoCandidates, o.Similarity);

        // Bursts give us a reference: a shot far softer than its sibling is the blurry take, even when its
        // absolute numbers look fine (inherently smooth scenes can't be judged on their own).
        foreach (var g in similarPhotos)
        {
            var best = g.Keep.Quality!;
            foreach (var it in g.Items)
            {
                var q = it.Item.Quality!;
                if (!ReferenceEquals(it.Item, g.Keep) && q.Sharpness < best.Sharpness * JunkScorer.RelativeBlur && q.Detail < best.Detail * 0.8)
                {
                    it.Item.Junk = JunkScorer.With(it.Item.Junk, 0.55, "Much blurrier than a similar shot");
                }
            }
        }

        var videoCandidates = all.Where(m => m.Kind == MediaKind.Video && m.Analyzed && m.Frames is { Length: > 0 } f &&
                                             f.Count(JunkScorer.UsableForMatching) * 2 > f.Length && !redundant.Contains(m))
            .ToList();
        var similarVideos = Grouper.SimilarVideos(videoCandidates, o.Similarity);

        var junk = all.Where(m => m.Junk is { Score: >= 0.35 })
            .OrderByDescending(m => m.Junk!.Score)
            .ToList();

        var errors = all.Where(m => m.Error is not null).ToList();
        return new ScanResults(all, exact, similarPhotos, similarVideos, junk, errors, scan.SkippedCloudOnly, scan.SkippedEmpty, videosAnalyzed);
    }

    /// <summary>iPhone Live Photos store a ~3s .MOV next to the .HEIC/.JPG. Those aren't "accidental short videos".</summary>
    private static void LinkLivePhotos(List<MediaInfo> all)
    {
        var images = all.Where(m => m.Kind == MediaKind.Image)
            .GroupBy(m => StemKey(m.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var v in all.Where(m => m.Kind == MediaKind.Video))
        {
            v.LivePhotoImage = null;
            if (v.DurationSec > 4.5) continue;
            if (images.TryGetValue(StemKey(v.Path), out var img))
            {
                v.LivePhotoImage = img.Path;
                img.LivePhotoVideo = v.Path;
            }
        }

        static string StemKey(string p) => Path.Combine(Path.GetDirectoryName(p) ?? "", Path.GetFileNameWithoutExtension(p));
    }

    private static void PrintSummary(ScanResults r, int junkThreshold, string reportPath, TimeSpan elapsed)
    {
        long wasted = r.Exact.Sum(g => g.Wasted);
        int extraCopies = r.Exact.Sum(g => g.Items.Count - 1);
        double cut = junkThreshold / 100.0;

        Console.WriteLine();
        Console.WriteLine($"Done in {ProgressBar.Fmt(elapsed)}.");
        Console.WriteLine($"  Exact duplicates : {r.Exact.Count:N0} sets, {extraCopies:N0} extra copies ({FormatBytes(wasted)} reclaimable)");
        Console.WriteLine($"  Similar photos   : {r.SimilarPhotos.Count:N0} sets ({r.SimilarPhotos.Sum(g => g.Items.Count):N0} photos)");
        if (r.VideosAnalyzed)
        {
            Console.WriteLine($"  Similar videos   : {r.SimilarVideos.Count:N0} sets ({r.SimilarVideos.Sum(g => g.Items.Count):N0} videos)");
        }

        Console.WriteLine($"  Likely junk      : {r.Junk.Count(m => m.Kind == MediaKind.Image && m.Junk!.Score >= cut):N0} photos, {r.Junk.Count(m => m.Kind == MediaKind.Video && m.Junk!.Score >= cut):N0} videos (score >= {junkThreshold})");
        if (r.Errors.Count > 0) Console.WriteLine($"  Unreadable       : {r.Errors.Count:N0} files");
        if (r.SkippedEmpty > 0) Console.WriteLine($"  Empty (0-byte)   : {r.SkippedEmpty:N0} files (ignored)");
        Console.WriteLine();
        Console.WriteLine($"Report: {reportPath}");
        Console.WriteLine("Nothing has been moved or deleted. Review the report, export your selection, then run `mediasweep quarantine`.");
    }

    public static string FormatBytes(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0.0} MB" : $"{b / 1024.0:0} KB";

    private static string Short(Exception e)
    {
        var msg = e.Message.ReplaceLineEndings(" ").Trim();
        return msg.Length > 200 ? msg[..200] + "…" : msg;
    }
}
