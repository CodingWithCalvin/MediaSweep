using System.IO;
using System.Text.Json;

namespace MediaSweep.Desktop.Tests;

internal static class MoveTests
{
    public static void Run(string work)
    {
        var library = Directory.CreateDirectory(Path.Combine(work, "photos")).FullName;
        var quarantine = Path.Combine(work, "quarantine");
        var run = Path.Combine(work, "run");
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
        var batch = MoveService.Move(selection, quarantine, run, preview);
        Check(batch.Entries.SequenceEqual(preview.Take(2)) && batch.Errors.Count == 2, "Skip changed and absent files.");
        Check(!File.Exists(photo.Path) && !File.Exists(movie.Path) && File.Exists(changed.Path), "Only reviewed files move.");
        Check(File.ReadAllText(preview[0].To) == "original" && File.ReadAllText(preview[1].To) == "companion",
            "Quarantine must preserve both files.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(batch.Manifest));
        Check(manifest.RootElement.GetArrayLength() == 2 && manifest.RootElement[0].GetProperty("From").GetString() == photo.Path
            && manifest.RootElement[0].GetProperty("To").GetString() == preview[0].To, "Manifest must list successful moves.");

        File.WriteAllText(batch.Manifest, "[]"); // Undo must rely on the private journal.
        File.WriteAllText(photo.Path, "replacement");
        var partial = MoveService.Undo(run, batch.Id);
        Check(partial.Errors.Count == 1 && File.ReadAllText(photo.Path) == "replacement" && File.Exists(preview[0].To),
            "Undo must preserve a conflicting file and the quarantined original.");
        Check(MoveService.History(run).Single().Entries.Single(e => e.Restored).From == movie.Path &&
            File.ReadAllText(movie.Path) == "companion", "Partial restores must persist.");
        File.Move(photo.Path, Path.Combine(library, "replacement.jpg"));
        var retried = MoveService.Undo(run, batch.Id);
        Check(retried.Errors.Count == 0 && retried.Entries.All(e => e.Restored) && File.ReadAllText(photo.Path) == "original",
            "Retry must restore only outstanding entries.");

        var sibling = Create("IMG #1 (1).jpg", "sibling");
        var prior = MoveService.Preview([photo, sibling], quarantine);
        File.WriteAllText(prior[0].To, "occupied");
        Reject<IOException>(() => MoveService.Move([photo, sibling], quarantine, run, prior));
        var next = MoveService.Move([photo, sibling], quarantine, run);
        Check(next.Entries.Count == 2 && next.Entries[0].To != next.Entries[1].To && File.ReadAllText(prior[0].To) == "occupied",
            "Reserve distinct paths for colliding names and reject outdated previews.");

        // Simulate a shutdown after one restore and before the journal was finalized.
        var journal = Path.Combine(run, "moves", next.Id + ".json");
        File.WriteAllText(journal, JsonSerializer.Serialize(new { Batch = next, Restoring = true }));
        File.Move(next.Entries[0].To, photo.Path);
        var recovered = MoveService.History(run).Single(b => b.Id == next.Id);
        Check(recovered.Entries[0].Restored && !recovered.Entries[1].Restored, "Recover an interrupted restore.");
        File.AppendAllText(next.Entries[1].To, " modified");
        Check(MoveService.Undo(run, next.Id).Errors.Count == 1 && !File.Exists(sibling.Path) &&
            File.Exists(next.Entries[1].To), "A changed quarantine file must stay in place.");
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
