using System.IO;
using System.Text;
using System.Text.Json;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop.Tests;

internal static class StorageTests
{
    public static async Task RunAsync(string work)
    {
        var root = Path.Combine(work, "history");
        var library = Path.Combine(work, "Photos");
        var settings = new Preferences
        {
            Similarity = 6, Excludes = ["Archive"], UseLlama = true,
            Managed = new() { PromptThreads = 3, ModelDirectory = Path.Combine(work, "models") }
        };
        FileDto Photo(int id, string name) => new(id, Path.Combine(library, name), name, library, null,
            "image", 120, 640, 480, "2026-01-01 10:00", 0, null, 0, [], null, false, 639028224000000001L, null);
        const string caption = "a decorated christmas tree with balls and lights";
        var captioned = Photo(0, "Summer.jpg") with { Review = new PhotoReview("local", true, caption) };
        var pet = Photo(1, "Summer - Copy.jpg") with { Review = new PhotoReview("local", true, "A dog is blocking the view.") };
        var flagged = Photo(2, "Winter.jpg") with
        {
            Junk = .92, Reasons = ["Low contrast"], Review = new PhotoReview("local", true, "Mostly white.")
        };
        var report = new ReportDto("2026-01-01 10:00:00", [library], new(6, 4, 8, 50), new(3, 0, 360, 120, 0, false),
            [captioned, pet, flagged],
            [new(0, [new(0, null, null), new(1, null, null)], 120)], [], [], [2], []);

        // Build the old on-disk layout independently of the production storage implementation.
        var legacy = new Dictionary<string, string>();
        legacy[Path.Combine(root, "settings.json")] = JsonSerializer.Serialize(settings);
        var analysis = new MediaInfo { Path = flagged.Path, Size = flagged.Size, MTimeTicks = flagged.MTimeTicks!.Value,
            Width = flagged.W, Height = flagged.H, Analyzed = true, FullHash = "abc" };
        legacy[Path.Combine(root, "cache.json")] = JsonSerializer.Serialize(new[] { analysis });
        legacy[Path.Combine(root, "vision-cache.json")] = JsonSerializer.Serialize(
            new Dictionary<string, VisionFinding> { ["scope/image"] = new(true, "Mostly white.") });
        legacy[Path.Combine(root, "not-junk.json")] = JsonSerializer.Serialize(new[]
        {
            new { Path = flagged.Path.ToUpperInvariant(), flagged.Size, flagged.MTimeTicks }
        });
        Run AddRun(string name, int day, int[]? picks)
        {
            var run = new Run(Guid.NewGuid().ToString("N"), name, [library], false, false, true,
                settings, new DateTimeOffset(2026, 1, day, 10, 0, 0, TimeSpan.Zero))
                { Status = "Ready for review", Activity = ["Completed review"] };
            var folder = Path.Combine(root, "runs", run.Id);
            legacy[Path.Combine(folder, "run.json")] = JsonSerializer.Serialize(run);
            legacy[Path.Combine(folder, "review.json")] = JsonSerializer.Serialize(report);
            if (picks != null) legacy[Path.Combine(folder, "selection.json")] = JsonSerializer.Serialize(picks);
            return run;
        }
        var custom = AddRun("Custom", 3, [0]);
        var cleared = AddRun("Cleared", 2, []);
        var untouched = AddRun("Untouched", 1, null);
        legacy[Path.Combine(root, "runs", Guid.NewGuid().ToString("N"), "run.json")] = "{broken";
        foreach (var (path, json) in legacy)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, json);
        }

        var store = new ScanStore(root);
        var runs = store.History(out int skipped);
        Check(File.Exists(Path.Combine(root, "mediasweep.db")) && skipped == 1 &&
              runs.Select(r => r.Id).SequenceEqual([custom.Id, cleared.Id, untouched.Id]),
            "Import every valid scan in date order and report the damaged record.");
        Check(JsonSerializer.Serialize(store.LoadPreferences()) == JsonSerializer.Serialize(settings) &&
              runs[0].Ready && runs[0].Activity.SequenceEqual(custom.Activity), "Preserve settings and scan activity.");
        var cache = store.Database.LoadAnalysis();
        Check(cache.Read([library], default).Single().FullHash == "abc" &&
              store.Database.LoadFindings("scope")["scope/image"].Flagged,
            "Import the per-file analysis cache and the model-specific vision cache.");
        cache.Remove(analysis.Path);
        cache.Save();
        var review = store.Open(runs[0]);
        Check(review.Selection.SetEquals([0]) && store.Open(runs[1]).Selection.Count == 0 &&
              store.Open(runs[2]).Selection.SetEquals([1]), "Distinguish saved picks, cleared picks and defaults.");
        foreach (var category in new[] { Category.Exact, Category.All })
        {
            var row = review.Rows(category, "", 50).Single(r => r.File.Id == captioned.Id);
            Check(row.Selected && row.CanSelect && !row.CanCorrect && row.FlagReason is null &&
                  row.File.Review?.Flagged != true && !row.Detail.Contains(caption, StringComparison.OrdinalIgnoreCase) &&
                  !row.Verdict.Contains(caption, StringComparison.OrdinalIgnoreCase),
                $"Hide the historical caption in {category} and preserve the manual pick without offering an AI correction.");
        }
        Check(review.Rows(Category.Model, "", 50).Count == 0 && review.Data.Files[captioned.Id].Review == captioned.Review,
            "A stored scene caption is not an active AI flag. Keep the original finding in the report.");
        Check(review.WithState(ReviewState.NotJunk).SequenceEqual([2]) && !review.ModelFlags.Any() && !review.JunkFiles(50).Any() &&
              JsonSerializer.Serialize(review.Data) == JsonSerializer.Serialize(report),
            "Apply the file-version correction without changing the original report.");

        store.SavePreferences(settings with { Similarity = 14 });
        store.SetNotJunk(custom, review, flagged.Id, false);
        store.SaveSelection(custom, []);
        store.SaveSelection(cleared, [1]);
        var again = new ScanStore(root);
        Check(!again.Database.LoadAnalysis().Read([library], default).Any(),
            "Restart must not re-import stale cache entries.");
        var history = again.History(out _);
        Check(history.Count == 3 && history[0].Options.Similarity == 6 && again.LoadPreferences().Similarity == 14,
            "Restart must preserve new preferences and each scan's original settings.");
        var reopened = again.Open(history[0]);
        var genuine = reopened.Rows(Category.Model, "", 50).Single();
        Check(genuine.File.Id == flagged.Id && genuine.FlagReason == "Mostly white." && genuine.CanCorrect &&
              JsonSerializer.Serialize(reopened.Data) == JsonSerializer.Serialize(report),
            "Reopen genuine flags with their reasons and preserve the raw report, including the old caption.");
        var picked = again.Open(history[1]);
        Check(picked.Selection.SetEquals([pet.Id]) && picked.Data.Files[pet.Id].Review == pet.Review &&
              picked.Rows(Category.Model, "", 50).All(row => row.File.Id != pet.Id),
            "Keep the dog photo's saved selection and original finding while excluding it from active AI flags.");
        Check(reopened.Selection.Count == 0 &&
              reopened.ModelFlags.Single().Review == flagged.Review && reopened.JunkFiles(50).Single().Id == flagged.Id,
            "A restart must not replay stale JSON over updated selections and corrections.");
        Check(legacy.All(entry => File.ReadAllBytes(entry.Key).SequenceEqual(Encoding.UTF8.GetBytes(entry.Value))),
            "Leave legacy files intact for recovery.");

        var editedPath = Path.Combine(library, "Winter - edited.png");
        reopened.Selection.Add(flagged.Id);
        again.SaveDecision(history[0], reopened, flagged.Id, ReviewState.Pending, editedPath);
        Check(reopened.ModelFlags.Any() && reopened.Selection.Contains(flagged.Id),
            "Saving a copy without processing must leave the review open.");
        again.SaveDecision(history[0], reopened, flagged.Id, ReviewState.Processed);
        Check(!reopened.ModelFlags.Any() && !reopened.JunkFiles(35).Any() && reopened.Selection.Count == 0,
            "Processing a photo clears its flags and pending selection.");
        again.SetCompleted(history[0], true);
        var restarted = new ScanStore(root);
        var completed = restarted.History(out _).First();
        var processed = restarted.Open(completed).Rows(Category.Processed, "", 50).Single();
        Check(completed.Completed && completed.Ready && !processed.CanSelect && processed.Processed &&
              processed.EditedPath == editedPath && processed.FlagReason == flagged.Review!.Reason &&
              restarted.Open(untouched).Rows(Category.Processed, "", 50).Single().File.Path == flagged.Path,
            "Completed scans stay accessible. Processed photos keep their reason and copy across scans.");
        restarted.SetCompleted(completed, false);
        var restored = restarted.Open(completed);
        restarted.SaveDecision(completed, restored, flagged.Id, ReviewState.Pending);
        var pending = restarted.Open(completed).Rows(Category.Model, "", 50).Single();
        Check(restarted.History(out _).First().Status == "Ready for review" && !pending.Selected &&
              pending.CanSelect && !pending.Processed && pending.EditedPath == editedPath,
            "Reopening a scan and a photo preserves the edit and leaves the original unchecked.");
        CheckDismissedRuns(Path.Combine(work, "dismissed"), report with
        {
            Stats = new(1, 0, flagged.Size, 0, 0, false), Files = [flagged with { Id = 0 }],
            Exact = [], Similar = [], Videos = [], Junk = [0]
        });
        CheckVersionOneUpgrade(Path.Combine(work, "version-one"));
    }

    private static void CheckDismissedRuns(string root, ReportDto report)
    {
        var store = new ScanStore(root);
        var original = new Run(Guid.NewGuid().ToString("N"), "Original", report.Roots.ToArray(), false, false, true,
            new Preferences { Model = "local" }, DateTimeOffset.UtcNow) { Status = "Ready for review" };
        store.Database.SaveRun(original, report);
        var review = store.Open(original);
        Check(review.Rows(Category.Model, "", 50).Single().FlagReason == "Mostly white." && review.JunkFiles(50).Any(),
            "Start with a genuine AI flag and a junk finding for the same photo.");
        store.SetNotJunk(original, review, 0, true);

        var later = original with { Id = Guid.NewGuid().ToString("N"), Name = "Later", Started = original.Started.AddMinutes(1) };
        store.Database.SaveRun(later, report);
        var restarted = new ScanStore(root);
        foreach (var run in new[] { original, later })
        {
            var opened = restarted.Open(run);
            Check(!opened.ModelFlags.Any() && !opened.JunkFiles(35).Any() &&
                  opened.DefaultCategory(false, 50) == Category.Junk && opened.DefaultCategory(true, 50) == Category.Rotation,
                $"{run.Name} scan must open an empty findings category instead of resurfacing a dismissed photo.");
            foreach (var category in new[] { Category.All, Category.NotJunk })
            {
                var row = opened.Rows(category, "", 50).Single();
                Check(row.NotJunk && row.CanCorrect && !row.CanSelect && row.File.Review is null && row.FlagReason is null,
                    $"{run.Name} scan must offer Undo in {category} without showing the dismissed AI reason.");
            }
        }
        restarted.SetNotJunk(later, restarted.Open(later), 0, false);
        Check(restarted.Open(original).Rows(Category.Model, "", 50).Single().FlagReason == "Mostly white.",
            "Undo in a later scan must restore the original finding in history.");
    }

    private static void CheckVersionOneUpgrade(string root)
    {
        Directory.CreateDirectory(root);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root, "mediasweep.db")};Pooling=False"))
        {
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = """
                CREATE TABLE not_junk (path_key TEXT NOT NULL, size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL,
                    PRIMARY KEY(path_key, size, mtime_ticks)) WITHOUT ROWID;
                INSERT INTO not_junk VALUES('PHOTO.JPG', 42, 678);
                PRAGMA user_version = 1;
                """;
            seed.ExecuteNonQuery();
        }
        using var migrated = new ScanDatabase(root).OpenConnection();
        using var query = migrated.CreateCommand();
        query.CommandText = "SELECT state FROM file_decisions WHERE path_key='PHOTO.JPG' AND size=42 AND mtime_ticks=678";
        Check((string?)query.ExecuteScalar() == "NotJunk", "Retain existing Not junk decisions during schema upgrade.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
