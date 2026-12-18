using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaSweep.Desktop;

internal sealed partial class ScanStore
{
    public MoveBatch Move(Run run, IReadOnlyList<MoveFile> files, string destination, IReadOnlyList<MoveEntry>? preview = null) =>
        MoveService.Move(files, destination, journal => Database.SaveMove(run.Id, journal), preview);

    public MoveBatch Undo(Run run, string batchId)
    {
        if (!Guid.TryParseExact(batchId, "N", out _)) throw new ArgumentException("Invalid move ID.");
        var journal = Database.ReadMoves(run.Id, batchId).SingleOrDefault()
            ?? throw new ArgumentException("Move history not found for this scan.");
        return MoveService.Undo(journal, update => Database.SaveMove(run.Id, update));
    }

    public List<MoveBatch> Moves(Run run) => Database.ReadMoves(run.Id).Select(MoveService.Recover).ToList();
}

internal sealed partial class ScanDatabase
{
    private const string MoveSchema = """
        CREATE TABLE move_batches (
            id TEXT PRIMARY KEY, run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            created_ticks INTEGER NOT NULL, destination TEXT NOT NULL, manifest TEXT NOT NULL,
            phase TEXT NOT NULL CHECK (phase IN ('moving', 'restoring', 'complete'))
        );
        CREATE INDEX moves_by_run ON move_batches(run_id, created_ticks DESC);
        CREATE TABLE move_entries (
            batch_id TEXT NOT NULL REFERENCES move_batches(id) ON DELETE CASCADE,
            position INTEGER NOT NULL, source TEXT NOT NULL, target TEXT NOT NULL,
            size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL, restored INTEGER NOT NULL,
            PRIMARY KEY(batch_id, position)
        ) WITHOUT ROWID;
        CREATE TABLE move_errors (
            batch_id TEXT NOT NULL REFERENCES move_batches(id) ON DELETE CASCADE,
            position INTEGER NOT NULL, message TEXT NOT NULL, PRIMARY KEY(batch_id, position)
        ) WITHOUT ROWID;
        """;

    // Each phase commits separately. No transaction spans filesystem operations.
    internal void SaveMove(string runId, MoveJournal journal)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        WriteMove(db, tx, runId, journal);
        tx.Commit();
    }

    private static void WriteMove(SqliteConnection db, SqliteTransaction tx, string runId, MoveJournal journal)
    {
        var batch = journal.Batch;
        var phase = journal.Moving ? "moving" : journal.Restoring ? "restoring" : "complete";
        using var header = Sql(db, tx, """
            INSERT INTO move_batches (id, run_id, created_ticks, destination, manifest, phase)
            VALUES ($id, $run, $created, $destination, $manifest, $phase)
            ON CONFLICT(id) DO UPDATE SET phase = excluded.phase WHERE move_batches.run_id = excluded.run_id
            """, ("$id", batch.Id), ("$run", runId), ("$created", batch.Created.UtcTicks),
            ("$destination", batch.Destination), ("$manifest", batch.Manifest), ("$phase", phase));
        if (header.ExecuteNonQuery() != 1) throw new InvalidDataException("Move ID belongs to another scan.");
        using var clear = Sql(db, tx, "DELETE FROM move_entries WHERE batch_id=$id; DELETE FROM move_errors WHERE batch_id=$id;",
            ("$id", batch.Id));
        clear.ExecuteNonQuery();

        using var insert = Sql(db, tx, """
            INSERT INTO move_entries (batch_id, position, source, target, size, mtime_ticks, restored)
            VALUES ($id, $i, $from, $to, $size, $ticks, $restored)
            """, ("$id", batch.Id), ("$i", 0), ("$from", ""), ("$to", ""), ("$size", 0L), ("$ticks", 0L), ("$restored", false));
        for (int i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            insert.Parameters["$i"].Value = i;
            insert.Parameters["$from"].Value = entry.From;
            insert.Parameters["$to"].Value = entry.To;
            insert.Parameters["$size"].Value = entry.Size;
            insert.Parameters["$ticks"].Value = entry.MTimeTicks;
            insert.Parameters["$restored"].Value = entry.Restored;
            insert.ExecuteNonQuery();
        }
        using var error = Sql(db, tx, "INSERT INTO move_errors (batch_id, position, message) VALUES ($id, $i, $message)",
            ("$id", batch.Id), ("$i", 0), ("$message", ""));
        for (int i = 0; i < batch.Errors.Count; i++)
        {
            error.Parameters["$i"].Value = i;
            error.Parameters["$message"].Value = batch.Errors[i];
            error.ExecuteNonQuery();
        }
    }

    internal List<MoveJournal> ReadMoves(string runId, string? batchId = null)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction(deferred: true);
        var journals = new List<MoveJournal>();
        using var query = Sql(db, tx, """
            SELECT id, created_ticks, destination, manifest, phase FROM move_batches
            WHERE run_id=$run AND ($id IS NULL OR id=$id) ORDER BY created_ticks DESC
            """, ("$run", runId), ("$id", batchId));
        using (var rows = query.ExecuteReader())
            while (rows.Read())
            {
                var batch = new MoveBatch(rows.GetString(0), new DateTimeOffset(rows.GetInt64(1), TimeSpan.Zero),
                    rows.GetString(2), rows.GetString(3), [], []);
                var phase = rows.GetString(4);
                journals.Add(new MoveJournal(batch, phase == "moving", phase == "restoring"));
            }

        foreach (var journal in journals)
        {
            var batch = journal.Batch;
            using var entries = Sql(db, tx, """
                SELECT source, target, size, mtime_ticks, restored FROM move_entries WHERE batch_id=$id ORDER BY position
                """, ("$id", batch.Id));
            using (var rows = entries.ExecuteReader())
                while (rows.Read())
                    batch.Entries.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetBoolean(4)));
            using var errors = Sql(db, tx, "SELECT message FROM move_errors WHERE batch_id=$id ORDER BY position", ("$id", batch.Id));
            using var messages = errors.ExecuteReader();
            while (messages.Read()) batch.Errors.Add(messages.GetString(0));
        }
        tx.Commit();
        return journals;
    }

    private static void ImportMoves(SqliteConnection db, SqliteTransaction tx, string runId, string runFolder)
    {
        var directory = Path.Combine(runFolder, "moves");
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            using var stream = File.OpenRead(file);
            var journal = JsonSerializer.Deserialize<MoveJournal>(stream);
            if (journal?.Batch is not { Entries: not null, Errors: not null } batch ||
                !Guid.TryParseExact(batch.Id, "N", out _) || batch.Id != Path.GetFileNameWithoutExtension(file) ||
                journal.Moving && journal.Restoring || !Path.IsPathFullyQualified(batch.Destination.AsSpan()) ||
                !Path.IsPathFullyQualified(batch.Manifest.AsSpan()))
                throw new InvalidDataException("Invalid move journal.");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(batch.Destination)) + Path.DirectorySeparatorChar;
            if (batch.Entries.Any(e => e is null || !Path.IsPathFullyQualified(e.From.AsSpan()) || !Path.IsPathFullyQualified(e.To.AsSpan()) ||
                    !Path.GetFullPath(e.To).StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid quarantine path in move journal.");
            WriteMove(db, tx, runId, journal);
        }
    }
}
