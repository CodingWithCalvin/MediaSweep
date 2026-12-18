using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal sealed partial class ScanDatabase
{
    private const int SchemaVersion = 3;
    private readonly string _connectionString;
    public string DatabasePath { get; }

    public ScanDatabase(string root)
    {
        Directory.CreateDirectory(root);
        DatabasePath = Path.Combine(root, "mediasweep.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, ForeignKeys = true, Pooling = false
        }.ToString();

        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        using var version = Sql(db, tx, "PRAGMA user_version");
        var current = (long)version.ExecuteScalar()!;
        if (current == SchemaVersion) return;
        if (current is not (0 or 1 or 2)) throw new InvalidDataException($"Unsupported MediaSweep database version {current}.");

        // Import and mark the database initialized in one commit. An interruption can safely retry.
        if (current == 0)
        {
            using var schema = Sql(db, tx, Schema + AnalysisSchema + MoveSchema);
            schema.ExecuteNonQuery();
        }
        if (current < 2)
        {
            // All v1 rows are existing Not junk decisions. Retain their exact file-version keys.
            using var upgrade = Sql(db, tx, """
                ALTER TABLE not_junk RENAME TO file_decisions;
                ALTER TABLE file_decisions ADD COLUMN state TEXT NOT NULL DEFAULT 'NotJunk'
                    CHECK(state IN ('Pending','NotJunk','Processed'));
                ALTER TABLE file_decisions ADD COLUMN edited_path TEXT;
                """);
            upgrade.ExecuteNonQuery();
        }
        using var replacements = Sql(db, tx, """
            CREATE TABLE photo_replacements (
                path_key TEXT NOT NULL, old_size INTEGER NOT NULL, old_mtime INTEGER NOT NULL,
                new_size INTEGER NOT NULL, new_mtime INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL,
                PRIMARY KEY (path_key, old_size, old_mtime)
            ) WITHOUT ROWID;
            """);
        replacements.ExecuteNonQuery();
        if (current == 0) ImportLegacy(db, tx, root);
        using var setVersion = Sql(db, tx, $"PRAGMA user_version = {SchemaVersion}");
        setVersion.ExecuteNonQuery();
        tx.Commit();
    }

    public SqliteConnection OpenConnection()
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private const string Schema = """
        CREATE TABLE preferences (
            id INTEGER PRIMARY KEY CHECK(id = 1), settings TEXT NOT NULL
        );
        CREATE TABLE runs (
            id TEXT PRIMARY KEY, name TEXT NOT NULL, roots TEXT NOT NULL,
            videos INTEGER NOT NULL, cloud INTEGER NOT NULL, vision INTEGER NOT NULL,
            options TEXT NOT NULL, started TEXT NOT NULL, status TEXT NOT NULL,
            activity TEXT NOT NULL, warning TEXT, has_selection INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE reports (
            run_id TEXT PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
            metadata TEXT NOT NULL
        );
        CREATE TABLE report_files (
            run_id TEXT NOT NULL REFERENCES reports(run_id) ON DELETE CASCADE,
            file_id INTEGER NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL,
            kind TEXT NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, taken TEXT NOT NULL,
            duration REAL NOT NULL, sharpness REAL, junk REAL NOT NULL, reasons TEXT NOT NULL,
            companion TEXT, live INTEGER NOT NULL, model TEXT, flagged INTEGER, reason TEXT,
            PRIMARY KEY (run_id, file_id)
        ) WITHOUT ROWID;
        CREATE TABLE selections (
            run_id TEXT NOT NULL, file_id INTEGER NOT NULL,
            PRIMARY KEY (run_id, file_id),
            FOREIGN KEY (run_id, file_id) REFERENCES report_files(run_id, file_id) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE TABLE not_junk (
            path_key TEXT NOT NULL, size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL,
            PRIMARY KEY (path_key, size, mtime_ticks)
        ) WITHOUT ROWID;
        CREATE TABLE vision_cache (
            cache_key TEXT PRIMARY KEY, flagged INTEGER NOT NULL, reason TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE import_errors (
            source TEXT PRIMARY KEY, message TEXT NOT NULL
        );
        """;

    private static T Decode<T>(string json) =>
        JsonSerializer.Deserialize<T>(json) ?? throw new InvalidDataException("Empty database record.");

    public Preferences LoadPreferences()
    {
        using var db = OpenConnection();
        using var cmd = Sql(db, null, "SELECT settings FROM preferences WHERE id=1");
        return cmd.ExecuteScalar() is string settings ? Decode<Preferences>(settings) : new();
    }

    public void SavePreferences(Preferences preferences)
    {
        using var db = OpenConnection();
        SavePreferences(db, null, preferences);
    }

    private static void SavePreferences(SqliteConnection db, SqliteTransaction? tx, Preferences preferences)
    {
        using var cmd = Sql(db, tx, "INSERT OR REPLACE INTO preferences(id,settings) VALUES(1,$settings)",
            ("$settings", JsonSerializer.Serialize(preferences)));
        cmd.ExecuteNonQuery();
    }

    public List<Run> History(out int unreadable)
    {
        using var db = OpenConnection();
        using var errors = Sql(db, null, "SELECT COUNT(*) FROM import_errors");
        unreadable = Convert.ToInt32(errors.ExecuteScalar());
        using var cmd = Sql(db, null, """
            SELECT id,name,roots,videos,cloud,vision,options,started,status,activity,warning FROM runs
            """);
        using var reader = cmd.ExecuteReader();
        var history = new List<Run>();
        while (reader.Read())
        {
            try
            {
                var run = new Run(reader.GetString(0), reader.GetString(1), Decode<string[]>(reader.GetString(2)),
                    reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5),
                    Decode<Preferences>(reader.GetString(6)), reader.GetDateTimeOffset(7))
                {
                    Status = reader.GetString(8), Activity = Decode<List<string>>(reader.GetString(9)),
                    Warning = reader.IsDBNull(10) ? null : reader.GetString(10)
                };
                ValidateRun(run);
                if (run.Status == "Scanning") run.Status = "Interrupted";
                history.Add(run);
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException) { unreadable++; }
        }
        return history.OrderByDescending(r => r.Started).ToList();
    }

    public Dictionary<string, VisionFinding> LoadFindings(string version)
    {
        using var db = OpenConnection();
        using var cmd = Sql(db, null, "SELECT cache_key,flagged,reason FROM vision_cache WHERE cache_key GLOB $prefix",
            ("$prefix", version + "/*"));
        using var r = cmd.ExecuteReader();
        var cache = new Dictionary<string, VisionFinding>();
        while (r.Read()) cache.Add(r.GetString(0), new VisionFinding(r.GetBoolean(1), r.GetString(2)));
        return cache;
    }

    public void SaveFindings(Dictionary<string, VisionFinding> findings)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        SaveFindings(db, tx, findings);
        tx.Commit();
    }

    private static void SaveFindings(SqliteConnection db, SqliteTransaction tx, Dictionary<string, VisionFinding> findings)
    {
        using var insert = Sql(db, tx, """
            INSERT OR REPLACE INTO vision_cache(cache_key,flagged,reason) VALUES($key,$flagged,$reason)
            """, ("$key", ""), ("$flagged", false), ("$reason", ""));
        foreach (var (key, finding) in findings)
        {
            if (finding is null || string.IsNullOrWhiteSpace(finding.Reason))
                throw new InvalidDataException("Invalid model cache entry.");
            insert.Parameters["$key"].Value = key;
            insert.Parameters["$flagged"].Value = finding.Flagged;
            insert.Parameters["$reason"].Value = finding.Reason;
            insert.ExecuteNonQuery();
        }
    }

    private static void ValidateRun(Run run)
    {
        if (!Guid.TryParseExact(run.Id, "N", out _) || run.Roots is not { Length: > 0 } ||
            run.Options is null || run.Activity is null)
            throw new InvalidDataException("Invalid scan record.");
    }

    public void SaveRun(Run run, ReportDto? report = null)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        SaveRun(db, tx, run);
        if (report is not null) SaveReport(db, tx, run.Id, report);
        tx.Commit();
    }

    private static void SaveRun(SqliteConnection db, SqliteTransaction tx, Run run)
    {
        ValidateRun(run);
        using var cmd = Sql(db, tx, """
            INSERT INTO runs(id,name,roots,videos,cloud,vision,options,started,status,activity,warning)
            VALUES($id,$name,$roots,$videos,$cloud,$vision,$options,$started,$status,$activity,$warning)
            ON CONFLICT(id) DO UPDATE SET status=excluded.status, activity=excluded.activity, warning=excluded.warning
            """, ("$id", run.Id), ("$name", run.Name), ("$roots", JsonSerializer.Serialize(run.Roots)),
            ("$videos", run.Videos), ("$cloud", run.Cloud), ("$vision", run.Vision),
            ("$options", JsonSerializer.Serialize(run.Options)), ("$started", run.Started),
            ("$status", run.Status), ("$activity", JsonSerializer.Serialize(run.Activity)), ("$warning", run.Warning));
        cmd.ExecuteNonQuery();
    }
}
