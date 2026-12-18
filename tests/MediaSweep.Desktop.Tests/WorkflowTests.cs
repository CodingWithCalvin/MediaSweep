using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using ImageMagick;

namespace MediaSweep.Desktop.Tests;

internal static class WorkflowTests
{
    private const string Reason = "Lens covered by a finger.";
    private const string Caption = "a decorated christmas tree with balls and lights";
    private const string Echo = "Use accidental_framing only for a pocket interior or just floor or ceiling with no subject. Otherwise set issue=non. A";

    public static async Task RunAsync(string work)
    {
        var library = Directory.CreateDirectory(Path.Combine(work, "library")).FullName;
        var original = Path.Combine(library, "Photo.jpg");
        var copy = Path.Combine(library, "Photo - Copy.jpg");
        var portrait = Path.Combine(library, "Portrait #1.jpg");
        using (var image = new MagickImage(MagickColors.White, 160, 120))
            File.WriteAllBytes(original, image.ToByteArray(MagickFormat.Jpeg));
        File.Copy(original, copy);
        using (var image = new MagickImage(MagickColors.Black, 120, 160))
            File.WriteAllBytes(portrait, image.ToByteArray(MagickFormat.Jpeg));
        var bytes = File.ReadAllBytes(portrait);
        File.WriteAllText(Path.Combine(library, "broken.jpg"), "invalid JPEG");

        var store = new ScanStore(Path.Combine(work, "history"));
        var ollama = new PhotoHandler();
        using var vision = new LocalVision(ollama);
        Run NewRun(bool model) => new(Guid.NewGuid().ToString("N"), "Photos",
            [library, library + Path.DirectorySeparatorChar], false, false, model,
            new Preferences
            {
                Threads = 2,
                Model = model ? LocalVision.DefaultModel : null,
                Destination = Path.Combine(work, "workflow-quarantine")
            }, DateTimeOffset.UtcNow);

        var run = NewRun(true);
        var progress = new List<ScanProgress>();
        await store.ScanAsync(run, vision, progress.Add, CancellationToken.None);
        Check(run.Ready && run.Warning is null, string.Join(Environment.NewLine, run.Activity));
        Check(progress.Any(p => p.Total == 3 && p.Completed == 3) && ollama.Chats == 2,
            "Review all decodable photos, reusing the model result for identical images.");
        var folder = store.Folder(run);

        store = new ScanStore(store.Root);
        var saved = store.History(out var unreadable).Single();
        Check(unreadable == 0 && saved.Id == run.Id && saved.Ready && saved.Activity.Count > 0,
            "The scan and its activity must survive a restart.");
        var review = store.Open(saved);
        CheckModelResults(review, folder);
        Check(!Directory.EnumerateFiles(store.Root, "*.json", SearchOption.AllDirectories).Any() &&
              store.Database.LoadAnalysis().Read([library], default).Single(m => m.Path == original).FullHash is not null,
            "Use SQLite for scan state and the incremental hash cache.");
        Check(review.Data.Stats.Photos == 4 && !review.Rows(Category.Errors, "", 50).Single().CanSelect,
            "Count overlapping roots once and prevent selection of unreadable files.");
        Check(review.IssueCount(50) == 4 && review.Rows(Category.Issues, "broken.jpg", 50).Single() is
              { CanSelect: false, Suggested: false, Verdict: "Unreadable" },
            "The combined results include unreadable files without offering to move them.");
        var pair = review.Rows(Category.Exact, "- Copy", 50);
        Check(pair.Count == 2 && review.SelectedFiles().Single().Path == copy, "Suggest only the extra copy.");
        var flag = review.Rows(Category.Model, "", 50).Single();
        Check(flag.File.Path == portrait && flag.FlagReason == Reason && flag.CanEdit && flag.CanProcess &&
              !flag.Selected && !flag.Suggested,
            "Model flags should only provide evidence for review.");
        CheckLinkedClip(review.Data, flag.File);
        review.Selection.Add(pair.Single(row => row.File.Path == original).File.Id);
        Check(review.EntireSets(review.SelectedFiles()) == 1, "Warn before moving an entire set.");

        review.Selection.Add(flag.File.Id);
        store.SaveSelection(saved, review.Selection);
        store.SetNotJunk(saved, review, flag.File.Id, true);
        Check(review.Rows(Category.Model, "", 50).Count == 0 && review.Rows(Category.Junk, portrait, 35).Count == 0 &&
              !review.Selection.Contains(flag.File.Id) && review.Selection.Count == 2,
            "Correct both findings and clear only the corrected file's move selection.");
        review = new ScanStore(store.Root).Open(saved);
        var corrected = review.Rows(Category.NotJunk, "", 50).Single();
        Check(corrected.NotJunk && !corrected.Selected && corrected.File.Path == portrait &&
              review.Data.Junk.Contains(flag.File.Id) && review.Data.Files[flag.File.Id].Review?.Flagged == true,
            "Reload the correction while retaining the original score and AI result.");
        store.SetNotJunk(saved, review, flag.File.Id, false);
        Check(review.Rows(Category.Model, "", 50).Single().File.Path == portrait &&
              review.Rows(Category.Junk, portrait, 50).Single().File.Path == portrait &&
              store.Open(saved).Rows(Category.NotJunk, "", 50).Count == 0 &&
              !store.Open(saved).Selection.Contains(flag.File.Id),
            "Undo the correction and restore both findings.");
        store.SetNotJunk(saved, review, pair.Single(r => r.File.Path == copy).File.Id, true);

        review.Selection.Clear();
        review.Selection.Add(flag.File.Id);
        store.SaveSelection(saved, review.Selection);
        var files = store.Open(saved).SelectedFiles();
        Check(files.Single().Path == portrait, "Restore the user's picks instead of the defaults.");
        var destination = saved.Options.Destination;
        var plan = MoveService.Preview(files, destination);
        var batch = store.Move(saved, files, destination, plan);
        review = store.Open(saved);
        var moved = review.Rows(Category.Model, "", 50).Single();
        Check(batch.Errors.Count == 0 && moved.CurrentPath == plan.Single().To && !moved.CanSelect && !moved.CanEdit &&
              review.Rows(Category.Issues, portrait, 50).Count == 0 &&
              review.Selection.Count == 0 && !File.Exists(portrait) && File.Exists(copy) &&
              File.ReadAllBytes(moved.CurrentPath).SequenceEqual(bytes),
            "Keep quarantined photos out of pending issues while retaining their preview in the dedicated view.");
        var undo = store.Undo(saved, review.Moves.Single().Id);
        var restored = store.Open(saved).Rows(Category.Issues, portrait, 50).Single();
        Check(undo.Errors.Count == 0 && restored.CanSelect && restored.CurrentPath == portrait &&
              !File.Exists(moved.CurrentPath) && File.ReadAllBytes(portrait).SequenceEqual(bytes),
            "Undo must restore the original bytes and preview location.");

        var requests = ollama.Requests;
        var standard = NewRun(false);
        await store.ScanAsync(standard, vision, _ => { }, CancellationToken.None);
        Check(standard.Ready && ollama.Requests == requests && store.Open(standard).Data.Files.All(f => f.Review is null),
            "A standard rescan must skip Ollama and cached model findings.");
        var rescanned = store.Open(standard);
        var extra = rescanned.Rows(Category.Exact, "", 50).Single(r => r.File.Path == copy);
        Check(extra.NotJunk && !extra.Suggested && !extra.Selected && rescanned.SelectedFiles().Count == 0 &&
              rescanned.Rows(Category.All, copy, 50).Single().NotJunk &&
              rescanned.Rows(Category.Junk, original, 50).Single().File.Path == original,
            "An unchanged copy stays visible without a move suggestion. Its identical sibling remains independently flagged.");
        using var skip = new CancellationTokenSource();
        var skipped = NewRun(true);
        await store.ScanAsync(skipped, vision, p =>
        {
            if (p.Stage.StartsWith("Reviewing photos") && p.Completed == 1) skip.Cancel();
        }, CancellationToken.None, skip.Token);
        Check(skipped.Ready && skipped.Warning?.Contains("skipped") == true &&
              store.Open(skipped).Data.Files.Count(f => f.Review is not null) == 1,
            "Skipping AI should finish the report and keep completed findings.");

        // Simulate a previous build accepting echoed instructions for the landscape photo.
        var scope = VisionFinding.Prompt + vision.CacheScope(LocalVision.DefaultModel);
        var version = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)));
        var echoKey = version + "/" + Convert.ToHexString(SHA256.HashData(ImageAnalyzer.Preview(original, 768)));
        Check(store.Database.LoadFindings(version).ContainsKey(echoKey), "Replace an existing cached answer.");
        store.Database.SaveFindings(new() { [echoKey] = new(true, Echo) });
        var again = NewRun(true);
        await store.ScanAsync(again, vision, _ => { }, CancellationToken.None);
        Check(again.Ready && again.Warning is null && ollama.Chats == 2 &&
              store.Open(standard).Data.Files.All(f => f.Review is null),
            "Recheck cached evidence without sending either photo back to the model or changing the original report.");
        var repeated = store.Open(again);
        CheckModelResults(repeated, store.Folder(again));
        Check(repeated.Rows(Category.NotJunk, "", 50).Single().File.Review is null &&
              File.ReadAllText(Path.Combine(store.Folder(again), "report.html")).Contains("\"moveProtected\":true"),
            "A dismissed duplicate stays out of model review and is protected in the new HTML report.");
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(copy).AddMinutes(-1));
        ollama.Installed = false;
        var unavailable = NewRun(true);
        await store.ScanAsync(unavailable, vision, _ => { }, CancellationToken.None);
        Check(unavailable.Ready && unavailable.Warning is not null && store.Open(unavailable).Data.Exact.Count == 1,
            "A missing model must leave the normal report available.");
        var changed = store.Open(unavailable);
        Check(changed.Rows(Category.NotJunk, "", 50).Count == 0 && changed.SelectedFiles().Single().Path == copy,
            "Reconsider a file when its modification time changes, even at the same path and size.");

        using var stop = new CancellationTokenSource();
        var cancelled = NewRun(false);
        await store.ScanAsync(cancelled, vision, _ => stop.Cancel(), stop.Token);
        var history = store.History(out unreadable);
        Check(unreadable == 0 && history.Count == 6 && history.Single(r => r.Id == cancelled.Id).Status == "Cancelled" &&
              !File.Exists(Path.Combine(store.Folder(cancelled), "report.html")),
            "Preserve cancelled history separately from completed reports.");

        var legacy = saved with { Id = Guid.NewGuid().ToString("N") };
        var echo = new PhotoReview(LocalVision.DefaultModel, true, Echo);
        store.Database.SaveRun(legacy, review.Data with
        {
            Files = review.Data.Files.Select(f => f.Path == original ? f with { Review = echo } : f).ToList()
        });
        var old = new ScanStore(store.Root).Open(legacy);
        var row = old.Rows(Category.Issues, original, 50).Single(r => r.File.Path == original);
        Check(old.Data.Files[row.File.Id].Review == echo && old.ModelFlags.Single().Path == portrait &&
              row.FlagReason is null && !row.Verdict.Contains("AI flag") && !row.Detail.Contains(Echo),
            "Hide a prompt echo when reopening an older scan while preserving its stored finding.");

        var orientationStore = new ScanStore(Path.Combine(work, "orientation-history"));
        // Seed a known recommendation so the workflow assertions don't depend on a model guessing a synthetic picture.
        using (var image = new MagickImage(MagickColors.Black, 120, 160))
        using (var half = new MagickImage(MagickColors.White, 60, 160))
        {
            image.Composite(half, 60, 0, CompositeOperator.Over);
            image.Write(portrait);
        }
        var key = RotationDetector.CacheVersion + "/" + Convert.ToHexString(SHA256.HashData(ImageAnalyzer.Preview(portrait, 224)));
        orientationStore.Database.SaveFindings(new() { [key] = RotationDetector.Suggest(3, .90f, 0, .92f) });
        var orientation = NewRun(false) with { Options = new Preferences { CheckRotation = true } };
        requests = ollama.Requests;
        await orientationStore.ScanAsync(orientation, vision, _ => { }, CancellationToken.None);
        Check(orientation.Ready && orientation.Warning is null, string.Join(Environment.NewLine, orientation.Activity));
        var reopened = new ScanStore(orientationStore.Root).Open(orientation);
        var rotated = reopened.Rows(Category.Rotation, "", 50).Single();
        var issue = reopened.Rows(Category.Issues, portrait, 50).Single(r => r.File.Path == portrait);
        Check(ollama.Requests == requests && !reopened.ModelFlags.Any() &&
              issue.NeedsRotation && !issue.Suggested && !issue.Verdict.Contains("AI flag") && rotated.File.Path == portrait &&
              rotated.FlagReason?.Contains("90° clockwise") == true && !rotated.Selected,
            "Open rotation suggestions with AI review off, without automatically selecting a photo.");
        orientationStore.SetNotJunk(orientation, reopened, rotated.File.Id, true);
        var rescan = orientation with { Id = Guid.NewGuid().ToString("N"), Activity = [] };
        await orientationStore.ScanAsync(rescan, vision, _ => { }, CancellationToken.None);
        var dismissed = new ScanStore(orientationStore.Root).Open(rescan);
        Check(rescan.Ready && !dismissed.Rotations.Any() &&
              dismissed.Rows(Category.NotJunk, "", 50).Single().File.Path == portrait &&
              !File.ReadAllText(Path.Combine(orientationStore.Folder(rescan), "report.html")).Contains("TinyLens") &&
              dismissed.Data.Files.Single(f => f.Path == portrait).Review is null,
            "Rescanning must apply Not junk before checking the rotation cache and exporting the report.");

        await CheckIncompleteReplies(work);
        await CheckReadRecovery(work);
    }

    private static async Task CheckReadRecovery(string work)
    {
        var library = Directory.CreateDirectory(Path.Combine(work, "read-recovery")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(library, "nested")).FullName;
        var path = Path.Combine(nested, "photo.jpg");
        using (var image = new MagickImage(MagickColors.Blue, 160, 120))
            image.Write(path);
        File.Copy(path, Path.Combine(library, "photo - Copy.jpg"));
        var store = new ScanStore(Path.Combine(work, "read-history"));
        using var vision = new LocalVision(new PhotoHandler());
        Run NewRun() => new(Guid.NewGuid().ToString("N"), "Read recovery", [library], false, false, false,
            new Preferences { CheckRotation = false }, DateTimeOffset.UtcNow);

        var first = NewRun();
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            await store.ScanAsync(first, vision, _ => { }, CancellationToken.None);
        var report = store.Open(first);
        var unreadable = report.Rows(Category.Errors, "", 50).Single();
        Check(first.Ready && report.Data.Files.Count == 2 && report.SelectedFiles().Count == 0 &&
              unreadable.CurrentPath == path && unreadable.PreviewPath is null && !unreadable.CanSelect,
            "Finish the scan without retrying an unreadable photo for preview or suggesting moves.");

        var retry = NewRun();
        var progress = new List<ScanProgress>();
        await store.ScanAsync(retry, vision, progress.Add, CancellationToken.None);
        var recovered = store.Open(retry);
        Check(retry.Ready && recovered.Data.Errors.Count == 0 && recovered.Data.Exact.Count == 1 &&
              progress.Any(p => p.Stage == "Analysing photos" && p.Total == 1 && p.Completed == 1),
            "Retry only the failed photo even when its size and timestamp have not changed.");
    }

    private static async Task CheckIncompleteReplies(string work)
    {
        // Distinct preview widths identify each request without assuming a directory traversal order.
        var library = Directory.CreateDirectory(Path.Combine(work, "partial-library")).FullName;
        for (uint width = 120; width < 125; width++)
        {
            using var image = new MagickImage(MagickColors.Blue, width, 160);
            image.Write(Path.Combine(library, $"{width}.jpg"));
        }
        var store = new ScanStore(Path.Combine(work, "partial-history"));
        var ollama = new PhotoHandler { IncompleteReplies = 3 };
        using var vision = new LocalVision(ollama);
        Run NewRun() => new(Guid.NewGuid().ToString("N"), "Partial review", [library], false, false, true,
            new Preferences { Model = LocalVision.DefaultModel, CheckRotation = false }, DateTimeOffset.UtcNow);

        var first = NewRun();
        var progress = new List<ScanProgress>();
        await store.ScanAsync(first, vision, progress.Add, CancellationToken.None);
        Check(first.Ready && first.Warning?.Contains("3") == true && ollama.Chats == 5 &&
              ollama.Widths.Distinct().Count() == 5,
            "Report three incomplete replies and keep checking later photos without retrying Ollama.");
        var steps = progress.Where(p => p.Stage.StartsWith("Reviewing photos")).ToList();
        Check(steps.All(p => p.Total == 5) && steps.Select(p => p.Completed).SequenceEqual(Enumerable.Range(0, 6)),
            "Advance review progress once per photo, including each incomplete reply.");
        var failed = ollama.Widths.Take(3).ToHashSet();
        var files = store.Open(first).Data.Files;
        Check(files.Count == 5 && files.All(f => failed.Contains(f.W) ? f.Review is null : f.Review?.Reason == Reason),
            "Leave truncated replies unreviewed and retain the subsequent valid findings.");

        store = new ScanStore(store.Root);
        var next = NewRun();
        await store.ScanAsync(next, vision, _ => { }, CancellationToken.None);
        Check(next.Ready && next.Warning is null && ollama.Chats == 8 && failed.SetEquals(ollama.Widths.Skip(5)) &&
              store.Open(next).Data.Files.All(f => f.Review?.Reason == Reason),
            "A rescan must retry only incomplete replies and reuse the two successful reviews from disk.");
    }

    private static void CheckModelResults(Review review, string folder)
    {
        var copies = review.Rows(Category.Exact, "", 50);
        Check(copies.Count == 2 && copies.All(row => (row.NotJunk ? row.File.Review is null : row.File.Review is { Flagged: false }) &&
              row.FlagReason is null && !row.Detail.Contains(Caption, StringComparison.OrdinalIgnoreCase) && !row.Detail.Contains(Echo)),
            "Omit captions and echoed instructions from the flags and file details, including on a cache hit.");
        Check(review.Data.Files.Count(f => f.Review is not null) == 3 - copies.Count(row => row.NotJunk) &&
              review.Rows(Category.Model, "", 50).Single().FlagReason == Reason,
            "Keep the supported obstruction finding.");
        foreach (var file in new[] { "report.html", "analysis.csv" })
        {
            var text = File.ReadAllText(Path.Combine(folder, file));
            var flag = file == "report.html" ? "\"flagged\":true" : ",True,";
            Check(text.Split(flag, StringSplitOptions.None).Length == 2 && text.Contains(Reason) &&
                  !text.Contains(Caption, StringComparison.OrdinalIgnoreCase) && !text.Contains(Echo),
                $"{file} must contain only the genuine flag and omit captions and prompt echoes.");
        }
    }

    private static void CheckLinkedClip(ReportWriter.ReportDto data, ReportWriter.FileDto original)
    {
        var clip = original with { Id = 1, Path = Path.ChangeExtension(original.Path, ".mov"), Kind = "video", Live = true, Review = null };
        var photo = original with { Id = 0, Live = true, Companion = clip.Path, Junk = 0, Reasons = [] };
        var pair = data with { Files = [photo, clip], Exact = [], Similar = [], Videos = [], Errors = [], Junk = [clip.Id] };
        var review = new Review(pair, [], [photo.Id], []);
        Check(review.SelectedFiles().Count == 2 && review.Rows(Category.Model, "", 50).Single().CanCorrect,
            "An AI-only finding can be corrected even without a junk score.");
        review.SetDecision(clip.Id, new(ReviewState.NotJunk));
        Check(review.SelectedFiles().Count == 0 && review.Rows(Category.All, "", 50).All(r => !r.CanSelect),
            "A corrected clip must not move indirectly with its Live Photo.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class PhotoHandler : HttpMessageHandler
    {
        public int Requests, IncompleteReplies;
        public readonly List<int> Widths = [];
        public int Chats => Widths.Count;
        public bool Installed = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/tags":
                    if (!Installed) return Json(new { models = Array.Empty<object>() });
                    return Json(new { models = new[] { new { name = LocalVision.DefaultModel } } });
                case "/api/show":
                    return Json(new { capabilities = new[] { "vision" } });
                case "/api/chat":
                {
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    using var image = new MagickImage(body.GetProperty("messages")[0].GetProperty("images")[0].GetBytesFromBase64());
                    Widths.Add((int)image.Width);
                    if (Chats <= IncompleteReplies)
                        return Json(new { done = true, done_reason = "length", message = new { content = "{\"issue\":" } });
                    var portrait = image.Height > image.Width;
                    var answer = new { issue = "obstruction", reason = portrait ? Reason : Caption };
                    var content = JsonSerializer.Serialize(answer);
                    return Json(new { done = true, done_reason = "stop", message = new { content } });
                }
                default:
                    throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
            }
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
