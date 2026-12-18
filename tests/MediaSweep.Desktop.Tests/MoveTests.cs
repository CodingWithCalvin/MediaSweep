using System.IO;
using System.Text.Json;

namespace MediaSweep.Desktop.Tests;

internal static class MoveTests
{
    public static void Run(string work)
    {
        var library = Directory.CreateDirectory(Path.Combine(work, "photos")).FullName;
        var quarantine = Path.Combine(work, "quarantine");
        var store = new ScanStore(Path.Combine(work, "history"));
        var run = new Run(Guid.NewGuid().ToString("N"), "Photos", [library], true, false, false, new Preferences(), DateTimeOffset.UtcNow);
        store.Database.SaveRun(run);
        MoveFile Create(string name, string contents)
        {
            var file = new FileInfo(Path.Combine(library, name));
            File.WriteAllText(file.FullName, contents);
            return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        }

        var photo = Create("IMG #1.jpg", "original");
        var movie = Create("IMG #1.mov", "companion");
        var changed = Create("edit.jpg", "before");
        var missing = photo with { Path = Path.Combine(library, "missing.jpg") };
        MoveFile[] selection = [photo, movie, photo, changed, missing];
        Reject<ArgumentException>(() => MoveService.Preview(selection, library));
        var preview = MoveService.Preview(selection, quarantine);
        Check(preview.Count == 4 && !Directory.Exists(quarantine), "Preview must deduplicate without writes.");

        File.SetLastWriteTimeUtc(changed.Path, new DateTime(changed.MTimeTicks, DateTimeKind.Utc).AddMinutes(-1));
        var batch = store.Move(run, selection, quarantine, preview);
        Check(batch.Entries.SequenceEqual(preview.Take(2)) && batch.Errors.Count == 2, "Skip changed and absent files.");
        Check(!File.Exists(photo.Path) && !File.Exists(movie.Path) && File.Exists(changed.Path), "Only reviewed files move.");
        Check(File.ReadAllText(preview[0].To) == "original" && File.ReadAllText(preview[1].To) == "companion",
            "Quarantine must preserve both files.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(batch.Manifest));
        Check(manifest.RootElement.GetArrayLength() == 2 && manifest.RootElement[0].GetProperty("From").GetString() == photo.Path
            && manifest.RootElement[0].GetProperty("To").GetString() == preview[0].To, "Manifest must list successful moves.");

        File.WriteAllText(batch.Manifest, "[]"); // Undo must rely on the private journal.
        store = new ScanStore(store.Root);
        Check(!Directory.Exists(Path.Combine(store.Folder(run), "moves")) && store.Moves(run).Single().Errors.SequenceEqual(batch.Errors),
            "The private journal and errors must survive a restart in SQLite only.");
        Reject<ArgumentException>(() => store.Undo(run with { Id = Guid.NewGuid().ToString("N") }, batch.Id));
        File.WriteAllText(photo.Path, "replacement");
        var partial = store.Undo(run, batch.Id);
        Check(partial.Errors.Count == 1 && File.ReadAllText(photo.Path) == "replacement" && File.Exists(preview[0].To),
            "Undo must preserve a conflicting file and the quarantined original.");
        Check(store.Moves(run).Single().Entries.Single(e => e.Restored).From == movie.Path &&
            File.ReadAllText(movie.Path) == "companion", "Partial restores must persist.");
        File.Move(photo.Path, Path.Combine(library, "replacement.jpg"));
        var retried = store.Undo(run, batch.Id);
        Check(retried.Errors.Count == 0 && retried.Entries.All(e => e.Restored) && File.ReadAllText(photo.Path) == "original",
            "Retry must restore only outstanding entries.");

        var sibling = Create("IMG #1 (1).jpg", "sibling");
        var prior = MoveService.Preview([photo, sibling], quarantine);
        File.WriteAllText(prior[0].To, "occupied");
        Reject<IOException>(() => store.Move(run, [photo, sibling], quarantine, prior));
        var next = store.Move(run, [photo, sibling], quarantine);
        Check(next.Entries.Count == 2 && next.Entries[0].To != next.Entries[1].To && File.ReadAllText(prior[0].To) == "occupied",
            "Reserve distinct paths for colliding names and reject outdated previews.");

        // Simulate a shutdown after one restore and before the journal was finalized.
        store.Database.SaveMove(run.Id, new MoveJournal(next, Restoring: true));
        File.Move(next.Entries[0].To, photo.Path);
        var recovered = new ScanStore(store.Root).Moves(run).Single(b => b.Id == next.Id);
        Check(recovered.Entries[0].Restored && !recovered.Entries[1].Restored, "Recover an interrupted restore.");
        File.AppendAllText(next.Entries[1].To, " modified");
        Check(store.Undo(run, next.Id).Errors.Count == 1 && !File.Exists(sibling.Path) &&
            File.Exists(next.Entries[1].To), "A changed quarantine file must stay in place.");

        Reject<IOException>(() => MoveService.Move([photo], quarantine, _ => throw new IOException("No journal available.")));
        Check(File.Exists(photo.Path), "A failed journal write must prevent the move.");
        Reject<IOException>(() => MoveService.Move([photo, missing], quarantine, journal =>
        {
            if (!journal.Moving) throw new IOException("Simulated shutdown before final commit.");
            store.Database.SaveMove(run.Id, journal);
        }));
        store = new ScanStore(store.Root);
        var interrupted = store.Moves(run).Single(b => b.Id != next.Id && b.Id != batch.Id);
        Check(interrupted.Entries.Single().From == photo.Path && !File.Exists(photo.Path), "Recover only files actually moved.");

        // The old private JSON journal can itself be a partially executed plan.
        var legacy = Path.Combine(work, "legacy");
        var folder = Path.Combine(legacy, "runs", run.Id);
        var journals = Directory.CreateDirectory(Path.Combine(folder, "moves"));
        var originalPlan = store.Database.ReadMoves(run.Id, interrupted.Id).Single().Batch;
        File.WriteAllText(Path.Combine(folder, "run.json"), JsonSerializer.Serialize(run));
        var oldJournal = Path.Combine(journals.FullName, interrupted.Id + ".json");
        var json = JsonSerializer.Serialize(new { Batch = originalPlan, Moving = true, Restoring = false });
        File.WriteAllText(oldJournal, json);
        var migrated = new ScanStore(legacy);
        var imported = migrated.Moves(run).Single();
        Check(imported.Entries.SequenceEqual(interrupted.Entries) && imported.Errors.Count > 0 &&
            File.ReadAllText(oldJournal) == json, "Import pending moves, recover their state and preserve the legacy file.");
        Check(store.Undo(run, interrupted.Id).Entries.Single().Restored && File.ReadAllText(photo.Path) == "original",
            "Recovered moves must be reversible.");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
