using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ImageMagick;

namespace MediaSweep.Desktop.Tests;

internal static class WorkflowTests
{
    private const string Reason = "Lens covered by a finger.";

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
        Check(File.ReadAllText(Path.Combine(folder, "report.html")).Contains(Reason) &&
              File.ReadAllText(Path.Combine(folder, "analysis.csv")).Contains(Reason),
            "Both standalone reports must include the local review.");

        store = new ScanStore(store.Root);
        var saved = store.History(out var unreadable).Single();
        Check(unreadable == 0 && saved.Id == run.Id && saved.Ready && saved.Activity.Count > 0,
            "The scan and its activity must survive a restart.");
        var review = store.Open(saved);
        Check(review.Data.Stats.Photos == 4 && !review.Rows(Category.Errors, "", 50).Single().CanSelect,
            "Count overlapping roots once and prevent selection of unreadable files.");
        var pair = review.Rows(Category.Exact, "- Copy", 50);
        Check(pair.Count == 2 && review.SelectedFiles().Single().Path == copy, "Suggest only the extra copy.");
        var flag = review.Rows(Category.Model, "", 50).Single();
        Check(flag.File.Path == portrait && flag.Detail.Contains(Reason) && !flag.Selected && !flag.Suggested,
            "Model flags should only provide evidence for review.");
        review.Selection.Add(pair.Single(row => row.File.Path == original).File.Id);
        Check(review.EntireSets(review.SelectedFiles()) == 1, "Warn before moving an entire set.");

        review.Selection.Clear();
        review.Selection.Add(flag.File.Id);
        ScanStore.Write(store.SelectionFile(saved), review.Selection.ToArray());
        var files = store.Open(saved).SelectedFiles();
        Check(files.Single().Path == portrait, "Restore the user's picks instead of the defaults.");
        var destination = saved.Options.Destination;
        var plan = MoveService.Preview(files, destination);
        var batch = MoveService.Move(files, destination, folder, plan);
        review = store.Open(saved);
        var moved = review.Rows(Category.Model, "", 50).Single();
        Check(batch.Errors.Count == 0 && moved.CurrentPath == plan.Single().To && !moved.CanSelect &&
              review.Selection.Count == 0 && !File.Exists(portrait) && File.Exists(copy) &&
              File.ReadAllBytes(moved.CurrentPath).SequenceEqual(bytes),
            "Open the quarantined preview from move history without moving the unselected copy.");
        var undo = MoveService.Undo(folder, review.Moves.Single().Id);
        var restored = store.Open(saved).Rows(Category.Model, "", 50).Single();
        Check(undo.Errors.Count == 0 && restored.CanSelect && restored.CurrentPath == portrait &&
              !File.Exists(moved.CurrentPath) && File.ReadAllBytes(portrait).SequenceEqual(bytes),
            "Undo must restore the original bytes and preview location.");

        var requests = ollama.Requests;
        var standard = NewRun(false);
        await store.ScanAsync(standard, vision, _ => { }, CancellationToken.None);
        Check(standard.Ready && ollama.Requests == requests && store.Open(standard).Data.Files.All(f => f.Review is null),
            "A standard rescan must skip Ollama and cached model findings.");
        using var skip = new CancellationTokenSource();
        var skipped = NewRun(true);
        await store.ScanAsync(skipped, vision, p =>
        {
            if (p.Stage.StartsWith("Reviewing photos") && p.Completed == 1) skip.Cancel();
        }, CancellationToken.None, skip.Token);
        Check(skipped.Ready && skipped.Warning?.Contains("skipped") == true &&
              store.Open(skipped).Data.Files.Count(f => f.Review is not null) == 1,
            "Skipping AI should finish the report and keep completed findings.");
        var again = NewRun(true);
        await store.ScanAsync(again, vision, _ => { }, CancellationToken.None);
        Check(again.Ready && store.Open(again).Data.Files.Count(f => f.Review is not null) == 3 && ollama.Chats == 2 &&
              store.Open(standard).Data.Files.All(f => f.Review is null),
            "Re-enable AI on another run, reusing the model cache and preserving the original report.");
        ollama.Installed = false;
        var unavailable = NewRun(true);
        await store.ScanAsync(unavailable, vision, _ => { }, CancellationToken.None);
        Check(unavailable.Ready && unavailable.Warning is not null && store.Open(unavailable).Data.Exact.Count == 1,
            "A missing model must leave the normal report available.");

        using var stop = new CancellationTokenSource();
        var cancelled = NewRun(false);
        await store.ScanAsync(cancelled, vision, _ => stop.Cancel(), stop.Token);
        var history = store.History(out unreadable);
        Check(unreadable == 0 && history.Count == 6 && history.Single(r => r.Id == cancelled.Id).Status == "Cancelled" &&
              !File.Exists(Path.Combine(store.Folder(cancelled), "report.html")),
            "Preserve cancelled history separately from completed reports.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class PhotoHandler : HttpMessageHandler
    {
        public int Requests, Chats;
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
                    Chats++;
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    using var image = new MagickImage(body.GetProperty("messages")[0].GetProperty("images")[0].GetBytesFromBase64());
                    var flagged = image.Height > image.Width;
                    var content = JsonSerializer.Serialize(new { flagged, reason = flagged ? Reason : "Intentional photo." });
                    return Json(new { done = true, done_reason = "stop", message = new { content } });
                }
                default:
                    throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
            }
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
