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

public sealed record ScanProgress(string Stage, int Completed, int? Total);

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
        try
        {
            var (results, reportPath) = await ScanCoreAsync(o, null, ct);
            PrintSummary(results, o.JunkThreshold, reportPath, total.Elapsed);

            if (o.OpenReport)
            {
                Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
            }

            return 0;
        }
        catch (DirectoryNotFoundException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            Console.WriteLine("Cancelled. Progress so far is cached; run the same command again to resume.");
            return 130;
        }
    }

    /// <summary>Scans and writes the standalone report and CSV without launching a browser.</summary>
    public static async Task<ScanResults> ScanAsync(ScanOptions o, Action<ScanProgress> progress, CancellationToken ct,
        Func<ScanResults, CancellationToken, Task>? beforeReport = null, IAnalysisStorage? analysisCache = null)
        => (await ScanCoreAsync(o, progress, ct, beforeReport, analysisCache)).Results;

    private static async Task<(ScanResults Results, string ReportPath)> ScanCoreAsync(
        ScanOptions o, Action<ScanProgress>? progress, CancellationToken ct,
        Func<ScanResults, CancellationToken, Task>? beforeReport = null, IAnalysisStorage? analysisCache = null)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var r in o.Roots)
        {
            if (!Directory.Exists(r)) throw new DirectoryNotFoundException($"folder not found: {r}");
        }

        var console = progress is null;

        Directory.CreateDirectory(o.OutDir);
        File.WriteAllText(Path.Combine(o.OutDir, FileScanner.ReportMarker), "MediaSweep report folder; excluded from scans.\n");

        if (console) Console.WriteLine($"Scanning {string.Join(", ", o.Roots)} ...");
        progress?.Invoke(new("Finding media", 0, null));
        var excludes = o.Excludes.Append(Path.GetFullPath(o.OutDir)).ToList();
        var scan = FileScanner.Scan(o.Roots, excludes, o.IncludeVideos, o.IncludeCloudOnly, n =>
        {
            if (console && !Console.IsOutputRedirected) Console.Write($"\r  found {n:N0} files...");
            progress?.Invoke(new("Finding media", n, null));
        }, ct);

        int imgCount = scan.Files.Count(f => f.Kind == MediaKind.Image);
        int vidCount = scan.Files.Count - imgCount;
        if (console)
        {
            if (!Console.IsOutputRedirected) Console.Write("\r".PadRight(40) + "\r");
            Console.WriteLine($"  {scan.Files.Count:N0} files: {imgCount:N0} photos, {vidCount:N0} videos");
            if (scan.SkippedCloudOnly > 0)
            {
                Console.WriteLine($"  skipped {scan.SkippedCloudOnly:N0} cloud-only files (not downloaded). Use --include-cloud-only to download and include them.");
            }
        }

        ct.ThrowIfCancellationRequested();
        progress?.Invoke(new("Loading cache", 0, null));
        var cache = AnalysisCache.Load(o.CachePath, analysisCache, o.Roots, ct);
        var all = new List<MediaInfo>(scan.Files.Count);
        foreach (var file in scan.Files)
        {
            ct.ThrowIfCancellationRequested();
            all.Add(cache.GetOrCreate(file));
        }
        cache.Prune(o.Roots, all.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase), ct);

        var videoAnalyzer = o.IncludeVideos ? VideoAnalyzer.TryCreate(o.FfmpegPath) : null;
        // The desktop flushes only changed rows. Keep its recovery window short even on long scans.
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(analysisCache is null ? 30 : 10));
        var autosave = AutoSaveAsync(cache, timer);
        try
        {
            await AnalyzeImagesAsync(all, o.Threads, progress, analysisCache, ct);
            if (console && o.IncludeVideos && vidCount > 0 && videoAnalyzer is null)
            {
                Console.WriteLine("  ffmpeg not found: videos get exact-duplicate checks only. Install it with: winget install Gyan.FFmpeg");
            }

            if (videoAnalyzer is not null) await AnalyzeVideosAsync(all, videoAnalyzer, Math.Clamp(o.Threads / 2, 1, 2), progress, analysisCache, ct);
            await HashCandidatesAsync(all, o.Threads, progress, analysisCache, ct);
        }
        finally
        {
            // Drain any periodic save before flushing completed work, including on cancellation.
            timer.Dispose();
            await autosave;
            progress?.Invoke(new("Saving analysis", 0, null));
            cache.Save();
        }

        ct.ThrowIfCancellationRequested();
        progress?.Invoke(new("Comparing media", 0, null));
        var results = Evaluate(all, o, scan, videoAnalyzer is not null, ct);
        if (beforeReport is not null)
        {
            ct.ThrowIfCancellationRequested();
            int previousErrors = results.Errors.Count;
            await beforeReport(results, ct);
            // Re-reading a cached photo for rotation or AI can expose a new disk error.
            // Do not recommend moving a copy when its proposed keeper is now unreadable.
            if (results.Errors.Count > previousErrors)
            {
                results.Exact.RemoveAll(g => g.Items.Any(m => m.Error is not null));
                results.SimilarPhotos.RemoveAll(g => g.Items.Any(m => m.Item.Error is not null));
                results.Junk.RemoveAll(m => m.Error is not null);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (console) Console.WriteLine("Writing report ...");
        progress?.Invoke(new("Writing report", 0, null));
        var reportPath = await ReportWriter.WriteAsync(results, o, ct);
        return (results, reportPath);
    }

    private static async Task AutoSaveAsync(AnalysisCache cache, PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync())
        {
            try { cache.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                // Retry at the final save.
            }
        }
    }

    private static async Task AnalyzeImagesAsync(List<MediaInfo> all, int threads, Action<ScanProgress>? progress,
        IAnalysisStorage? cache, CancellationToken ct)
    {
        var todo = all.Where(m => m.Kind == MediaKind.Image && !m.Analyzed && m.Error is null).ToList();
        if (todo.Count == 0)
        {
            if (progress is null) Console.WriteLine("  photos: all up to date (cached)");
            return;
        }

        using var bar = new ProgressBar("Analysing photos", todo.Count, progress);
        // JPEGs decode at reduced size. Other codecs can hold multiple full-size pixel buffers
        // through orientation and resizing, so limit those independently of the worker setting.
        using var fullSize = new SemaphoreSlim(2);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, 8), CancellationToken = ct };
        await Parallel.ForEachAsync(todo, options, async (m, token) =>
        {
            bool large = !ImageAnalyzer.IsJpeg(m.Path);
            if (large) await fullSize.WaitAsync(token);
            try
            {
                ImageAnalyzer.Analyze(m);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m.Error = Short(e);
            }
            finally
            {
                if (large) fullSize.Release();
            }

            cache?.Record(m);
            bar.Tick();
        });
    }

    private static async Task AnalyzeVideosAsync(List<MediaInfo> all, VideoAnalyzer analyzer, int threads,
        Action<ScanProgress>? progress, IAnalysisStorage? cache, CancellationToken ct)
    {
        var todo = all.Where(m => m.Kind == MediaKind.Video && !m.Analyzed && m.Error is null).ToList();
        if (todo.Count == 0)
        {
            if (progress is null && all.Any(m => m.Kind == MediaKind.Video)) Console.WriteLine("  videos: all up to date (cached)");
            return;
        }

        using var bar = new ProgressBar("Analysing videos", todo.Count, progress);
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

            cache?.Record(m);
            bar.Tick();
        });
    }

    /// <summary>Only files that share a size with another file can be byte-identical, so only those get hashed.</summary>
    private static async Task HashCandidatesAsync(List<MediaInfo> all, int threads, Action<ScanProgress>? progress,
        IAnalysisStorage? cache, CancellationToken ct)
    {
        // Do not reopen an unreadable file for a second pass or suggest its sibling for removal.
        var sameSize = all.Where(m => m.Error is null).GroupBy(m => m.Size)
            .Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        var needQuick = sameSize.Where(m => m.QuickHash is null).ToList();
        if (needQuick.Count > 0)
        {
            using var bar = new ProgressBar("Checking same-size files", needQuick.Count, progress);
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

                cache?.Record(m);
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
            using var bar = new ProgressBar("Confirming duplicates", needFull.Count, progress);
            await Parallel.ForEachAsync(needFull, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, 4), CancellationToken = ct }, async (m, token) =>
            {
                try
                {
                    m.FullHash = await ContentHasher.FullHashAsync(m.Path, token);
                }
                catch (IOException e)
                {
                    m.Error ??= Short(e);
                }
                catch (UnauthorizedAccessException e)
                {
                    m.Error ??= Short(e);
                }

                cache?.Record(m);
                bar.Tick();
            });
        }
    }

    public static ScanResults Evaluate(List<MediaInfo> all, ScanOptions o, ScanResult scan, bool videosAnalyzed, CancellationToken ct = default)
    {
        LinkLivePhotos(all);
        foreach (var m in all) m.Junk = JunkScorer.Score(m);

        var exact = Grouper.ExactDuplicates(all.Where(m => m.Error is null));

        // Each exact-duplicate set is represented by its keeper in the visual comparison, so the
        // "similar" view doesn't repeat what the "exact" view already shows.
        var redundant = exact.SelectMany(g => g.Items.Where(i => !ReferenceEquals(i, g.Keep))).ToHashSet(ReferenceEqualityComparer.Instance);

        var photoCandidates = all.Where(m => m.Kind == MediaKind.Image && m.Error is null && m.Analyzed && m.Quality is not null &&
                                             JunkScorer.UsableForMatching(m.Quality) && !redundant.Contains(m))
            .ToList();
        var similarPhotos = Grouper.SimilarImages(photoCandidates, o.Similarity, ct);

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

        var videoCandidates = all.Where(m => m.Kind == MediaKind.Video && m.Error is null && m.Analyzed && m.Frames is { Length: > 0 } f &&
                                             f.Count(JunkScorer.UsableForMatching) * 2 > f.Length && !redundant.Contains(m))
            .ToList();
        var similarVideos = Grouper.SimilarVideos(videoCandidates, o.Similarity, ct);

        var junk = all.Where(m => m.Error is null && m.Junk is { Score: >= 0.35 })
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
