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
    // Stored in the scan's existing settings snapshot. Null identifies scans before the built-in checker.
    public bool? CheckRotation { get; init; }
    public ManagedOptions Managed { get; init; } = new();
    [JsonIgnore] public string? ModelName => !UseLlama ? Model : Managed.UseExisting ? $"llama.cpp · port {Managed.Port}" :
        string.IsNullOrWhiteSpace(Managed.ModelFile) ? ManagedDownloads.ProfileName : Path.GetFileName(Managed.ModelFile);
    public string Destination { get; init; } = "";
}

internal sealed record Run(string Id, string Name, string[] Roots, bool Videos, bool Cloud, bool Vision,
    Preferences Options, DateTimeOffset Started)
{
    // WPF tracks selected history items by hash even while a scan's status and warnings change.
    public bool Equals(Run? other) => other is not null && Id == other.Id;
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);

    public string Status { get; set; } = "Scanning";
    public List<string> Activity { get; init; } = [];
    public string? Warning { get; set; }
    [JsonIgnore] public bool Completed => Status == "Complete";
    [JsonIgnore] public bool CheckRotation => Options.CheckRotation == true;
    [JsonIgnore] public bool Ready => Completed || Status == "Ready for review";
    [JsonIgnore] public string Label => (Completed ? "Archived" : Status) + (Vision ? Warning is null ? "  ·  AI" : "  ·  AI partial" : "");
    [JsonIgnore] public string Date => Started.ToLocalTime().ToString("MMM d, yyyy · HH:mm:ss");
    [JsonIgnore] public string Library => string.Join(Environment.NewLine, Roots);
    public void Log(string message) => Activity.Add($"{DateTime.Now:HH:mm:ss}    {message}");
    public void Warn(string message)
    {
        Warning = string.IsNullOrEmpty(Warning) ? message : Warning + " " + message;
        Log(message);
    }
}

/// <summary>Each scan owns an immutable report and a separate, editable selection and move history.</summary>
internal sealed partial class ScanStore
{
    public string Root { get; }
    internal ScanDatabase Database { get; }

    public ScanStore(string root)
    {
        Root = Path.GetFullPath(root);
        Database = new ScanDatabase(Root);
    }

    public string Folder(Run run) => Path.Combine(Root, "runs", run.Id);
    public Preferences LoadPreferences() => Database.LoadPreferences();
    public void SavePreferences(Preferences preferences) => Database.SavePreferences(preferences);
    public List<Run> History(out int unreadable) => Database.History(out unreadable);
    public void SaveSelection(Run run, IEnumerable<int> ids) => Database.SaveSelection(run.Id, ids);

    public Review Open(Run run)
    {
        var (data, selection, decisions) = Database.LoadReview(run.Id);
        return new Review(data, Moves(run), selection, decisions);
    }

    public void SetCompleted(Run run, bool completed)
    {
        if (!run.Ready) throw new InvalidOperationException("Only a finished scan can be marked complete.");
        if (run.Completed == completed) return;
        var updated = run with { Status = completed ? "Complete" : "Ready for review", Activity = [.. run.Activity] };
        updated.Log(completed ? "Marked scan complete and archived it." : "Reopened scan for review.");
        Database.SaveRun(updated);
        run.Status = updated.Status;
        run.Activity.Add(updated.Activity[^1]);
    }

    public void SetNotJunk(Run run, Review review, int id, bool notJunk) =>
        SaveDecision(run, review, id, notJunk ? ReviewState.NotJunk : ReviewState.Pending);

    public void SaveDecision(Run run, Review review, int id, ReviewState state, string? editedPath = null)
    {
        var previous = review.Decisions.GetValueOrDefault(id);
        var decision = previous with { State = state, EditedPath = editedPath ?? previous.EditedPath };
        Database.SaveDecision(run.Id, review.CurrentFile(id), decision,
            state == ReviewState.Pending ? review.Selection : review.SelectionWithout(id));
        review.SetDecision(id, decision);
    }

    public void SaveReplacement(Run run, Review review, int id, PhotoVersion replacement, ReviewState state)
    {
        var previous = review.CurrentFile(id);
        // The file has already changed. Keep stale move picks disabled even if the database write fails.
        review.SetDecision(id, new FileDecision(state, Replacement: replacement));
        Database.SaveReplacement(run.Id, previous, replacement, state, review.Selection);
    }

    public async Task ScanAsync(Run run, LocalVision vision, Action<ScanProgress> progress, CancellationToken ct,
        CancellationToken skipVision = default)
    {
        Database.SaveRun(run);
        var settings = run.Options;
        // The desktop supplies its own cache provider. Never pass the database as a CLI JSON cache path.
        var options = new ScanOptions(run.Roots, Folder(run), string.Empty,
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
            var results = await ScanCommand.ScanAsync(options, Report, ct, async (scan, token) =>
            {
                int resolved = Database.ApplyDecisions(scan.All, token);
                if (resolved > 0) run.Log($"Applied {resolved:N0} saved Not junk or Processed decisions.");
                if (run.CheckRotation) CheckRotations(scan, run, Report, token);
                if (run.Vision) await InspectPhotosAsync(scan, run, vision, Report, token, skipVision);
            }, analysisCache: Database.LoadAnalysis());
            var data = CreateData(results, options, includeAll: true);
            run.Log($"{data.Stats.Photos:N0} photos · {data.Stats.Videos:N0} videos · {data.Errors.Count:N0} unreadable");
            foreach (var error in data.Errors.Take(5)) run.Log($"Unreadable · {error.Path} · {error.Error}");
            if (results.SkippedCloudOnly + results.SkippedEmpty > 0)
                run.Log($"Skipped {results.SkippedCloudOnly:N0} cloud-only files and {results.SkippedEmpty:N0} empty files.");
            if (!results.VideosAnalyzed && data.Stats.Videos > 0)
                run.Log("ffmpeg unavailable. Videos received exact duplicate checks only.");
            run.Status = "Ready for review";
            Database.SaveRun(run, data);
            return;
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
        Database.SaveRun(run);
    }

    private sealed class SetupProgress(Action<ScanProgress> report) : IProgress<string>
    {
        public void Report(string value) => report(new(value, 0, null));
    }

    // A cached analysis may be valid even though the original has since become unreadable.
    // Record this as a file error so later review stages and the gallery skip the same source.
    private static byte[] ReviewPreview(ScanResults results, MediaInfo photo, int size)
    {
        try { return ImageAnalyzer.Preview(photo.Path, size); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            photo.Error = ex.Message;
            results.Errors.Add(photo);
            throw;
        }
    }

    private async Task InspectPhotosAsync(ScanResults results, Run run, LocalVision vision,
        Action<ScanProgress> report, CancellationToken scanToken, CancellationToken skipVision)
    {
        var model = run.Options.ModelName!;
        var photos = results.All.Where(m => CanReview(m) && m.Review?.Flagged != true).ToList();
        if (photos.Count == 0) return;
        using var review = CancellationTokenSource.CreateLinkedTokenSource(scanToken, skipVision);
        var ct = review.Token;
        int checkedCount = 0, cached = 0, failures = 0, consecutiveTimeouts = 0;
        bool persist = !(run.Options.UseLlama && run.Options.Managed.UseExisting);
        var cache = new Dictionary<string, VisionFinding>();
        var pending = new Dictionary<string, VisionFinding>();
        void SaveCache()
        {
            if (!persist || pending.Count == 0) return;
            try
            {
                Database.SaveFindings(pending);
                pending.Clear();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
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

            if (persist) cache = Database.LoadFindings(version);
            var stage = "Reviewing photos with " + model;
            report(new(stage, 0, photos.Count));
            foreach (var photo in photos)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var jpeg = ReviewPreview(results, photo, 768);
                    var key = version + "/" + Convert.ToHexString(SHA256.HashData(jpeg));
                    if (cache.TryGetValue(key, out var finding))
                    {
                        cached++;
                        finding = finding.RecheckCached();
                    }
                    else
                    {
                        finding = managed is null ? await vision.InspectAsync(model, jpeg, ct) :
                            await managed.InspectAsync(jpeg, ct);
                        consecutiveTimeouts = 0;
                        cache[key] = finding;
                        if (persist) pending[key] = finding;
                    }
                    photo.Review = new PhotoReview(model, finding.Flagged, finding.Reason);
                    checkedCount++;
                    if (checkedCount % 100 == 0) SaveCache();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (photo.Error is not null || ex is JsonException or InvalidDataException or TimeoutException
                        or ImageMagick.MagickException or FileNotFoundException or UnauthorizedAccessException))
                {
                    if (++failures <= 5) run.Log($"Skipped {Path.GetFileName(photo.Path)} · {ex.Message}");
                    // A bad answer is specific to this photo. Only live requests tell us whether
                    // the server is responding, so cache hits and preview failures leave the count alone.
                    if (ex is JsonException or InvalidDataException) consecutiveTimeouts = 0;
                    if (ex is TimeoutException) consecutiveTimeouts++;
                }
                report(new(stage, checkedCount + failures, photos.Count));
                if (consecutiveTimeouts >= 3 && checkedCount + failures < photos.Count)
                    throw new TimeoutException("Three requests in a row timed out. Check the local model or increase the request timeout.");
            }
            if (failures > 0)
                run.Warn($"AI review checked {checkedCount:N0} of {photos.Count:N0} photos and skipped {failures:N0}. See Progress for details.");
        }
        catch (OperationCanceledException) when (skipVision.IsCancellationRequested && !scanToken.IsCancellationRequested)
        {
            run.Warn($"AI review skipped. Kept {checkedCount:N0} of {photos.Count:N0} photo checks.");
        }
        catch (Exception e) when (!scanToken.IsCancellationRequested)
        {
            // An optional model failure must not cost the user the normal report.
            run.Warn($"Local photo review stopped after {checkedCount:N0} of {photos.Count:N0}. {e.Message}");
        }
        finally
        {
            run.Log($"{model} · {checkedCount:N0} reviewed · {cached:N0} cached · {photos.Count(p => p.Review?.Flagged == true):N0} flagged");
            SaveCache();
        }
    }
}
