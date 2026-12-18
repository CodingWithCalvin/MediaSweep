using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal sealed record Preferences
{
    public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 16);
    public int Similarity { get; init; } = 10;
    public string[] Excludes { get; init; } = [];
    public string? Model { get; init; }
    public bool UseLlama { get; init; }
    public ManagedOptions Managed { get; init; } = new();
    [JsonIgnore] public string? ModelName => !UseLlama ? Model : Managed.UseExisting ? $"llama.cpp · port {Managed.Port}" :
        string.IsNullOrWhiteSpace(Managed.ModelFile) ? ManagedDownloads.ProfileName : Path.GetFileName(Managed.ModelFile);
    public string Destination { get; init; } = "";
}

internal sealed record Run(string Id, string Name, string[] Roots, bool Videos, bool Cloud, bool Vision,
    Preferences Options, DateTimeOffset Started)
{
    public string Status { get; set; } = "Scanning";
    public List<string> Activity { get; init; } = [];
    public string? Warning { get; set; }
    [JsonIgnore] public bool Ready => Status == "Ready for review";
    [JsonIgnore] public string Label => Status + (Vision ? Warning is null ? "  ·  AI" : "  ·  AI partial" : "");
    [JsonIgnore] public string Date => Started.ToLocalTime().ToString("MMM d, yyyy · HH:mm:ss");
    [JsonIgnore] public string Library => string.Join(Environment.NewLine, Roots);
    public void Log(string message) => Activity.Add($"{DateTime.Now:HH:mm:ss}    {message}");
}

/// <summary>Each scan owns an immutable report and a separate, editable selection and move history.</summary>
internal sealed class ScanStore(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string Folder(Run run) => Path.Combine(Root, "runs", run.Id);
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string SelectionFile(Run run) => Path.Combine(Folder(run), "selection.json");
    private string SummaryFile(Run run) => Path.Combine(Folder(run), "run.json");
    private string ReportFile(Run run) => Path.Combine(Folder(run), "review.json");

    public static T Read<T>(string file)
    {
        using var input = File.OpenRead(file);
        return JsonSerializer.Deserialize<T>(input) ?? throw new InvalidDataException($"Empty file: {file}");
    }

    public static void Write<T>(string file, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, data);
        File.Move(temp, file, true);
    }

    public List<Run> History(out int unreadable)
    {
        unreadable = 0;
        var history = new List<Run>();
        var runs = Directory.CreateDirectory(Path.Combine(Root, "runs"));
        foreach (var dir in runs.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(dir.Name, "N", out _)) continue;
            try
            {
                var run = Read<Run>(Path.Combine(dir.FullName, "run.json"));
                if (run.Id != dir.Name || run.Roots is not { Length: > 0 } || run.Options is null)
                    throw new InvalidDataException("Invalid scan record.");
                if (run.Status == "Scanning") run.Status = "Interrupted";
                history.Add(run);
            }
            catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                unreadable++;
            }
        }
        return history.OrderByDescending(r => r.Started).ToList();
    }

    public Review Open(Run run)
    {
        var selected = SelectionFile(run);
        return new Review(Read<ReportDto>(ReportFile(run)), MoveService.History(Folder(run)),
            File.Exists(selected) ? Read<int[]>(selected) : null);
    }

    public async Task ScanAsync(Run run, LocalVision vision, Action<ScanProgress> progress, CancellationToken ct,
        CancellationToken skipVision = default)
    {
        Write(SummaryFile(run), run);
        var settings = run.Options;
        var options = new ScanOptions(run.Roots, Folder(run), Path.Combine(Root, "cache.json"),
            settings.Similarity, 50, settings.Threads, run.Videos, run.Cloud, [.. settings.Excludes, Root], null, false);
        string? stage = null;
        void Report(ScanProgress p)
        {
            if (stage != p.Stage)
            {
                run.Log(p.Stage + (p.Total.HasValue ? $" · {p.Total:N0} files" : ""));
                stage = p.Stage;
            }
            progress(p);
        }

        try
        {
            var results = await ScanCommand.ScanAsync(options, Report, ct, run.Vision
                ? (results, token) => InspectPhotosAsync(results, run, vision, Report, token, skipVision)
                : null);
            var data = CreateData(results, options, includeAll: true);
            Write(ReportFile(run), data);
            run.Log($"{data.Stats.Photos:N0} photos · {data.Stats.Videos:N0} videos · {data.Errors.Count:N0} unreadable");
            if (results.SkippedCloudOnly + results.SkippedEmpty > 0)
                run.Log($"Skipped {results.SkippedCloudOnly:N0} cloud-only files and {results.SkippedEmpty:N0} empty files.");
            if (!results.VideosAnalyzed && data.Stats.Videos > 0)
                run.Log("ffmpeg unavailable. Videos received exact duplicate checks only.");
            run.Status = "Ready for review";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Cancelled";
            run.Log("Scan cancelled. Start another scan to reuse the saved analysis.");
        }
        catch (Exception e)
        {
            run.Status = "Scan failed";
            run.Log(e.Message);
        }
        Write(SummaryFile(run), run);
    }

    private sealed class SetupProgress(Action<ScanProgress> report) : IProgress<string>
    {
        public void Report(string value) => report(new(value, 0, null));
    }

    private async Task InspectPhotosAsync(ScanResults results, Run run, LocalVision vision,
        Action<ScanProgress> report, CancellationToken scanToken, CancellationToken skipVision)
    {
        var model = run.Options.ModelName!;
        var photos = results.All.Where(m => m.Kind == MediaKind.Image && m.Analyzed && m.Error is null).ToList();
        if (photos.Count == 0) return;
        using var review = CancellationTokenSource.CreateLinkedTokenSource(scanToken, skipVision);
        var ct = review.Token;
        int checkedCount = 0, cached = 0, failures = 0, consecutiveFailures = 0;
        bool persist = !(run.Options.UseLlama && run.Options.Managed.UseExisting);
        var path = Path.Combine(Root, "vision-cache.json");
        var cache = new Dictionary<string, VisionFinding>();
        void SaveCache()
        {
            if (!persist || checkedCount == cached) return;
            try { Write(path, cache); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                persist = false;
                run.Log("Could not save the model cache. " + ex.Message);
            }
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            var options = run.Options.Managed;
            await using var managed = run.Options.UseLlama
                ? await ManagedVision.StartAsync(options, new SetupProgress(report), ct)
                : null;
            if (managed is null)
            {
                report(new("Checking Ollama", 0, null));
                if (!(await vision.ModelsAsync(true, ct)).Contains(model))
                    throw new InvalidOperationException($"Choose an installed vision model in Settings. {model} is unavailable.");
            }

            // A running endpoint can switch models. Only reuse its answers within this scan.
            var scope = managed is null ? vision.CacheScope(model) : managed.CacheScope ?? run.Id;
            var version = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(VisionFinding.Prompt + scope)));

            if (persist && File.Exists(path))
            {
                try { cache = Read<Dictionary<string, VisionFinding>>(path); }
                catch (JsonException) { run.Log("Rebuilding the local model cache."); }
            }
            report(new("Reviewing photos with " + model, 0, photos.Count));
            foreach (var photo in photos)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var jpeg = ImageAnalyzer.Preview(photo.Path, 768);
                    var key = version + "/" + Convert.ToHexString(SHA256.HashData(jpeg));
                    if (cache.TryGetValue(key, out var finding)) cached++;
                    else cache[key] = finding = managed is null ? await vision.InspectAsync(model, jpeg, ct) :
                        await managed.InspectAsync(jpeg, ct);
                    photo.Review = new PhotoReview(model, finding.Flagged, finding.Reason);
                    checkedCount++;
                    consecutiveFailures = 0;
                    if (checkedCount % 100 == 0) SaveCache();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is JsonException or InvalidDataException or TimeoutException or ImageMagick.MagickException or FileNotFoundException)
                {
                    if (++failures <= 5) run.Log($"Skipped {Path.GetFileName(photo.Path)} · {ex.Message}");
                    if (++consecutiveFailures >= 3) throw;
                }
                report(new("Reviewing photos with " + model, checkedCount + failures, photos.Count));
            }
            if (failures > 0) run.Warning = $"AI review skipped {failures:N0} photos. See Progress for details.";
        }
        catch (OperationCanceledException) when (skipVision.IsCancellationRequested && !scanToken.IsCancellationRequested)
        {
            run.Warning = $"AI review skipped. Kept {checkedCount:N0} of {photos.Count:N0} photo checks.";
            run.Log(run.Warning);
        }
        catch (Exception e) when (!scanToken.IsCancellationRequested)
        {
            // An optional model failure must not cost the user the normal report.
            run.Warning = $"Local photo review stopped after {checkedCount:N0} of {photos.Count:N0}. {e.Message}";
            run.Log(run.Warning);
        }
        finally
        {
            run.Log($"{model} · {checkedCount:N0} reviewed · {cached:N0} cached · {photos.Count(p => p.Review?.Flagged == true):N0} flagged");
            SaveCache();
        }
    }
}
