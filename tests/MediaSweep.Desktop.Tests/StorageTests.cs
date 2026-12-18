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
        foreach (var category in new[] { Category.Issues, Category.Exact, Category.All })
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
        CheckIssues(report);
        CheckDismissedRuns(Path.Combine(work, "dismissed"), report with
        {
            Stats = new(1, 0, flagged.Size, 0, 0, false), Files = [flagged with { Id = 0 }],
            Exact = [], Similar = [], Videos = [], Junk = [0]
        });
        CheckReplacements(Path.Combine(work, "replacements"), report with
        {
            Exact = [new(2, [new(2, null, null), new(1, null, null)], 120)]
        }, analysis);
        CheckVersionUpgrade(Path.Combine(work, "version-one"), 1);
        CheckVersionUpgrade(Path.Combine(work, "version-two"), 2);
        CheckRunDeletion(Path.Combine(work, "deletion"));
    }

    private static void CheckRunDeletion(string work)
    {
        var store = new ScanStore(Path.Combine(work, "history"));
        var library = Directory.CreateDirectory(Path.Combine(work, "photos")).FullName;
        FileDto Photo(int id)
        {
            var file = new FileInfo(Path.Combine(library, $"photo-{id}.jpg"));
            File.WriteAllText(file.FullName, $"original {id}");
            return new(id, file.FullName, file.Name, library, null, "image", file.Length, 10, 20,
                "", 0, null, 0, [], null, false, file.LastWriteTimeUtc.Ticks, null);
        }
        var report = new ReportDto("2026-01-01 10:00:00", [library], new(6, 4, 8, 50), new(3, 0, 30, 0, 0, false),
            [Photo(0), Photo(1), Photo(2)], [], [], [], [], []);
        Run Create(string name, string status = "Ready for review")
        {
            var run = new Run(Guid.NewGuid().ToString("N"), name, [library], false, false, false,
                new Preferences(), DateTimeOffset.UtcNow) { Status = status };
            store.Database.SaveRun(run, run.Ready ? report : null);
            return run;
        }
        var active = Create("Active");
        var archived = Create("Archived", "Complete");
        var keep = Create("Keep");
        var unfinished = Create("Unfinished", "Scanning");
        foreach (var invalid in new[] { unfinished, active with { Id = "invalid" } })
        {
            try { store.DeleteRun(invalid); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException) { continue; }
            throw new InvalidOperationException("Reject deletion of an invalid or running scan.");
        }
        unfinished.Status = "Scan failed";
        store.Database.SaveRun(unfinished);
        Check(store.DeleteRun(unfinished) is null, "A failed scan can be removed without a report or folder.");

        store.SetNotJunk(active, store.Open(active), 0, true);
        store.Database.SaveFindings(new() { ["model/preview"] = new(true, "Mostly white.") });
        var cache = store.Database.LoadAnalysis();
        var photo = report.Files[0];
        cache.Record(new MediaInfo { Path = photo.Path, Size = photo.Size, MTimeTicks = photo.MTimeTicks!.Value,
            Analyzed = true, FullHash = "preserved" });
        cache.Save();
        store.SaveSelection(keep, [1]);
        store.SaveSelection(archived, [1]);
        store.SaveSelection(active, [1, 2]);
        var batch = store.Move(active, store.Open(active).SelectedFiles(), Path.Combine(work, "quarantine"));
        var manifest = File.ReadAllText(batch.Manifest);
        File.WriteAllText(report.Files[2].Path, "replacement");
        var pending = store.Undo(active, batch.Id).Entries.Single(e => !e.Restored);
        Check(store.PendingUndoCount(active) == 1 && store.PendingUndoCount(archived) == 0,
            "Only outstanding moves in the selected scan count toward the deletion warning.");

        string[] Reports(Run run)
        {
            var folder = Directory.CreateDirectory(store.Folder(run)).FullName;
            string[] names = ["report.html", "analysis.csv", FileScanner.ReportMarker];
            var paths = names.Select(name => Path.Combine(folder, name)).ToArray();
            foreach (var path in paths) File.WriteAllText(path, run.Name);
            return paths;
        }
        var generated = Reports(active).Concat(Reports(archived)).ToArray();
        var retained = Reports(keep);
        var backup = Path.Combine(store.Folder(active), "run.json");
        var nested = Path.Combine(Directory.CreateDirectory(Path.Combine(store.Folder(active), "notes")).FullName, "report.html");
        File.WriteAllText(backup, "legacy");
        File.WriteAllText(nested, "personal");
        Check(store.DeleteRun(active) is null && store.DeleteRun(archived) is null,
            "Removing active and completed scans should tolerate unrelated files.");
        var reopened = new ScanStore(store.Root);
        var remaining = reopened.Open(keep);
        Check(reopened.History(out _).Single().Id == keep.Id && reopened.Moves(active).Count == 0 &&
              remaining.Selection.SetEquals([1]) && remaining.WithState(ReviewState.NotJunk).Single() == 0 &&
              reopened.Database.LoadAnalysis().Read([library], default).Single().FullHash == "preserved" &&
              reopened.Database.LoadFindings("model")["model/preview"].Flagged,
            "Delete only the chosen scans and their journals, preserving shared decisions, caches and other selections.");
        Check(!generated.Any(File.Exists) && retained.All(File.Exists) && File.ReadAllText(backup) == "legacy" &&
              File.ReadAllText(nested) == "personal", "Remove only generated files directly inside the deleted scans' folders.");
        Check(File.ReadAllText(report.Files[0].Path) == "original 0" && File.ReadAllText(report.Files[1].Path) == "original 1" &&
              File.ReadAllText(report.Files[2].Path) == "replacement" && File.ReadAllText(pending.To) == "original 2" &&
              File.ReadAllText(batch.Manifest) == manifest, "Preserve originals, restored files, quarantined files and the manifest.");
        using var db = reopened.Database.OpenConnection();
        using var query = db.CreateCommand();
        query.CommandText = "PRAGMA foreign_key_check";
        Check(query.ExecuteScalar() is null, "Deleting history must leave no orphan report, selection or move records.");
    }

    private static void CheckIssues(ReportDto report)
    {
        FileDto FileAt(int id, string name) => report.Files[0] with
        {
            Id = id, Name = name, Path = Path.Combine(report.Roots[0], name), Review = null
        };
        var rotation = FileAt(3, "Sideways.jpg") with
        {
            Review = new PhotoReview("legacy", true, "The image is sideways."), Junk = .72
        };
        var low = FileAt(4, "Dim.jpg") with { Junk = .42 };
        var video = FileAt(5, "Movie.mp4") with { Kind = "video" };
        var other = FileAt(6, "Clip.mp4") with { Kind = "video" };
        var review = new Review(report with
        {
            Files = [.. report.Files, rotation, low, video, other], Junk = [2, 3, 4],
            Similar = [new(2, [new(2, 0, 0), new(0, 2, 1)], 0)],
            Videos = [new(5, [new(5, 0, 0), new(6, 6, 15)], 0)]
        }, [], null, []);
        var rows = review.Rows(Category.Issues, "", 50);
        Check(review.IssueCount(50) == 6 && rows.Count == 6 && rows.All(r => r.GroupLabel is null) &&
              rows.Select(r => r.File.Id).ToHashSet().SetEquals([0, 1, 2, 3, 5, 6]),
            "Count each pending file once, including comparison keepers and excluding scores below the threshold.");
        var shared = rows.Single(r => r.File.Id == 0);
        var keeper = rows.Single(r => r.File.Id == 2);
        Check(shared.Verdict == "Exact #1 · Keep · Similar #1 · Near copy" && shared.Suggested && !shared.IsKeeper &&
              keeper.IsKeeper && keeper.Verdict == "Similar #1 · Keep · Junk 92 · AI flag" &&
              rows.Where(r => r.Suggested).Select(r => r.File.Id).ToHashSet().SetEquals([0, 1]) &&
              review.Selection.SetEquals([0, 1]),
            "Combine roles without promoting a score, model flag or loose video match to a move suggestion.");
        Check(review.Rows(Category.Issues, "- copy", 50).Select(r => r.File.Id).SequenceEqual([0, 1, 2]) &&
              review.Rows(Category.Exact, "- copy", 50).All(r => r.GroupLabel == "Exact #1") &&
              review.Rows(Category.Photos, "", 50).All(r => r.GroupLabel == "Similar #1") &&
              review.Rows(Category.Videos, "Clip", 50).All(r => r.GroupLabel == "Similar video #1"),
            "A search keeps related sets together. Dedicated views share one header per comparison.");
        Check(rows.Single(r => r.File.Id == 3) is { NeedsRotation: true, Verdict: "Needs rotation · Junk 72" } &&
              review.IssueCount(35) == 7 && review.Rows(Category.Issues, "Sideways", 75).Single().Verdict == "Needs rotation",
            "Show the rotation once, even for a historical AI finding, and update scores when the threshold changes.");

        var tracked = new HashSet<ResultRow> { shared };
        var changes = new List<string?>();
        shared.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        shared.Selected = false;
        shared.Selected = false;
        Check(changes.SequenceEqual([nameof(ResultRow.Selected)]) && tracked.Contains(shared),
            "Notify both selection controls once and keep the row identity stable.");

        review.SetDecision(1, new(ReviewState.NotJunk));
        Check(review.Rows(Category.Issues, "Summer", 50).Single(r => r.File.Id == 0).Verdict == "Similar #1 · Near copy",
            "Resolving an exact copy removes only the orphaned exact keeper label.");
        review.SetDecision(0, new(ReviewState.Processed));
        Check(review.IssueCount(50) == 4 && review.Rows(Category.Issues, "Winter", 50).Single() is
              { Verdict: "Junk 92 · AI flag", IsKeeper: false, Suggested: false },
            "Keep independent findings when the last extra in a group is processed.");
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
                  opened.IssueCount(50) == 0 && opened.Rows(Category.Issues, "", 50).Count == 0,
                $"{run.Name} scan must open an empty Issues view after the last finding is dismissed.");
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

    private static void CheckReplacements(string root, ReportDto report, MediaInfo analysis)
    {
        var store = new ScanStore(root);
        var original = new Run(Guid.NewGuid().ToString("N"), "Original", report.Roots.ToArray(), false, false, true,
            new Preferences(), DateTimeOffset.UtcNow) { Status = "Ready for review" };
        var previous = original with { Id = Guid.NewGuid().ToString("N"), Name = "Earlier scan" };
        var photo = report.Files[2];
        store.Database.SaveRun(original, report);
        store.Database.SaveRun(previous, report);
        store.SaveSelection(previous, [0, 1, 2]);
        var review = store.Open(original);
        review.Selection.UnionWith([0, 2]); // File 1 is the suggested duplicate of the keeper being edited.
        store.SaveDecision(original, review, photo.Id, ReviewState.Pending, Path.Combine(root, "old-copy.png"));
        var cache = store.Database.LoadAnalysis();
        cache.Record(analysis);
        cache.Save();

        var first = new PhotoVersion(96, photo.MTimeTicks!.Value + 100, 480, 640);
        store.SaveReplacement(original, review, photo.Id, first, ReviewState.Pending);
        var restarted = new ScanStore(root);
        Check(!restarted.Database.LoadAnalysis().Read(report.Roots.ToArray(), default).Any(),
            "Evict the replaced photo's analysis.");
        foreach (var opened in new[] { review, restarted.Open(original), restarted.Open(previous) })
        {
            var rows = opened.Rows(Category.All, "", 50);
            var row = rows.Single(r => r.File.Id == photo.Id);
            Check(row.File.Size == first.Size && row.File.MTimeTicks == first.MTimeTicks &&
                  row.File.W == first.Width && row.File.H == first.Height && row.File.Review is null &&
                  row.EditedPath is null && row.Decision.State == ReviewState.Pending &&
                  JsonSerializer.Serialize(opened.Data) == JsonSerializer.Serialize(report),
                "Show the replacement without its old finding or copy link and keep the saved report intact.");
            Check(opened.Selection.SetEquals([0]) && opened.SelectedFiles().Single().Path == report.Files[0].Path &&
                  rows.Where(r => r.File.Id is 1 or 2).All(r => !r.CanSelect && !r.Suggested) && opened.IssueCount(50) == 0,
                "Block stale picks for both the edited keeper and its duplicate, preserving unrelated selections.");
        }

        Run Rescan(PhotoVersion version)
        {
            var run = original with { Id = Guid.NewGuid().ToString("N"), Name = "Rescan" };
            var updated = photo with { Size = version.Size, MTimeTicks = version.MTimeTicks, W = version.Width,
                H = version.Height, Junk = 0, Reasons = [], Review = null };
            restarted.Database.SaveRun(run, report with
            {
                Files = [report.Files[0], report.Files[1], updated], Exact = [], Junk = [],
                Stats = new(3, 0, 240 + version.Size, 0, 0, false)
            });
            return run;
        }

        var intermediate = Rescan(first);
        var second = new PhotoVersion(80, first.MTimeTicks + 100, 320, 240);
        restarted.SaveReplacement(original, restarted.Open(original), photo.Id, second, ReviewState.Processed);
        var latest = Rescan(second);
        foreach (var run in new[] { original, intermediate, latest })
        {
            var row = restarted.Open(run).Rows(Category.Processed, "", 50).Single();
            Check(row.File.MTimeTicks == second.MTimeTicks && row.File.Size == second.Size &&
                  row.File.W == second.Width && row.File.H == second.Height && row.EditedPath is null,
                "Repeated edits must lead every saved version and the rescan to the latest processed photo.");
        }
        restarted.SaveDecision(original, restarted.Open(original), photo.Id, ReviewState.Pending);
        Check(!restarted.Open(latest).Decisions.ContainsKey(photo.Id) &&
              restarted.Open(original).Decisions[photo.Id].Replacement == second,
            "Reopening from history must clear the latest decision and retain the replacement mapping.");
    }

    private static void CheckVersionUpgrade(string root, int version)
    {
        Directory.CreateDirectory(root);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root, "mediasweep.db")};Pooling=False"))
        {
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = version == 1 ? """
                CREATE TABLE not_junk (path_key TEXT NOT NULL, size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL,
                    PRIMARY KEY(path_key, size, mtime_ticks)) WITHOUT ROWID;
                INSERT INTO not_junk VALUES('PHOTO.JPG', 42, 678);
                PRAGMA user_version = 1;
                """ : """
                CREATE TABLE file_decisions (path_key TEXT NOT NULL, size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL,
                    state TEXT NOT NULL, edited_path TEXT, PRIMARY KEY(path_key, size, mtime_ticks)) WITHOUT ROWID;
                INSERT INTO file_decisions VALUES('PHOTO.JPG', 42, 678, 'Processed', 'copy.png');
                PRAGMA user_version = 2;
                """;
            seed.ExecuteNonQuery();
        }
        using var migrated = new ScanDatabase(root).OpenConnection();
        using var query = migrated.CreateCommand();
        query.CommandText = "SELECT state,edited_path FROM file_decisions WHERE path_key='PHOTO.JPG' AND size=42 AND mtime_ticks=678";
        using (var row = query.ExecuteReader())
        {
            Check(row.Read() && (version == 1
                ? row.GetString(0) == "NotJunk" && row.IsDBNull(1)
                : row.GetString(0) == "Processed" && row.GetString(1) == "copy.png"),
                $"Retain v{version} decisions and copy links during schema upgrade.");
        }
        query.CommandText = "PRAGMA user_version";
        Check((long)query.ExecuteScalar()! == 3, $"Upgrade v{version} to v3.");
        query.CommandText = "SELECT COUNT(*) FROM photo_replacements";
        Check((long)query.ExecuteScalar()! == 0, "An upgrade must start with an empty replacement history.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
