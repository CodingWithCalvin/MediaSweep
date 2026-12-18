using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal sealed partial class ScanDatabase
{
    // Use the same version key as LoadReview, before the models and standalone reports run.
    public int ApplyDecisions(List<MediaInfo> files, CancellationToken ct)
    {
        using var db = OpenConnection();
        using var cmd = Sql(db, null, """
            SELECT path_key,size,mtime_ticks FROM file_decisions WHERE state IN ('NotJunk','Processed')
            """);
        using var rows = cmd.ExecuteReader();
        var resolved = new HashSet<(string Path, long Size, long Modified)>();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            resolved.Add((rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2)));
        }
        int count = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            file.ReviewResolved = resolved.Count > 0 && resolved.Contains((file.Path.ToUpperInvariant(), file.Size, file.MTimeTicks));
            if (file.ReviewResolved) count++;
        }
        return count;
    }

    private static void SaveReport(SqliteConnection db, SqliteTransaction tx, string runId, ReportDto report)
    {
        // The summary and ordered duplicate groups are immutable. File rows can be joined
        // with user decisions without editing or rewriting the scan results.
        if (report.Files is null || report.Settings is null || report.Stats is null ||
            report.Exact is null || report.Similar is null || report.Videos is null ||
            report.Errors is null || report.Junk is null)
            throw new InvalidDataException("Incomplete scan report.");
        using var summary = Sql(db, tx, "INSERT INTO reports(run_id,metadata) VALUES($run,$metadata)",
            ("$run", runId), ("$metadata", JsonSerializer.Serialize(report with { Files = [] })));
        summary.ExecuteNonQuery();
        using var insert = Sql(db, tx, """
            INSERT INTO report_files(run_id,file_id,path,size,mtime_ticks,kind,width,height,taken,duration,
                                     sharpness,junk,reasons,companion,live,model,flagged,reason)
            VALUES($run,$id,$path,$size,$mtime,$kind,$width,$height,$taken,$duration,
                   $sharp,$junk,$reasons,$companion,$live,$model,$flagged,$reason)
            """, ("$run", runId));
        var p = insert.Parameters;
        foreach (var name in new[] { "$id", "$path", "$size", "$mtime", "$kind", "$width", "$height", "$taken",
            "$duration", "$sharp", "$junk", "$reasons", "$companion", "$live", "$model", "$flagged", "$reason" })
            p.AddWithValue(name, DBNull.Value);
        insert.Prepare();
        for (int i = 0; i < report.Files.Count; i++)
        {
            var f = report.Files[i];
            if (f is null || f.Id != i || f.MTimeTicks is null || string.IsNullOrEmpty(f.Path) || f.Reasons is null)
                throw new InvalidDataException("Invalid report file.");
            p["$id"].Value = i;
            p["$path"].Value = f.Path;
            p["$size"].Value = f.Size;
            p["$mtime"].Value = f.MTimeTicks;
            p["$kind"].Value = f.Kind;
            p["$width"].Value = f.W;
            p["$height"].Value = f.H;
            p["$taken"].Value = f.Taken;
            p["$duration"].Value = f.Dur;
            p["$sharp"].Value = (object?)f.Sharp ?? DBNull.Value;
            p["$junk"].Value = f.Junk;
            p["$reasons"].Value = JsonSerializer.Serialize(f.Reasons);
            p["$companion"].Value = (object?)f.Companion ?? DBNull.Value;
            p["$live"].Value = f.Live;
            p["$model"].Value = (object?)f.Review?.Model ?? DBNull.Value;
            p["$flagged"].Value = (object?)f.Review?.Flagged ?? DBNull.Value;
            p["$reason"].Value = (object?)f.Review?.Reason ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
    }

    public (ReportDto Data, int[]? Selection, Dictionary<int, FileDecision> Decisions) LoadReview(string runId)
    {
        using var db = OpenConnection();
        using var summary = Sql(db, null, """
            SELECT metadata,has_selection FROM reports JOIN runs ON id=run_id WHERE run_id=$run
            """, ("$run", runId));
        ReportDto data;
        List<int>? selected;
        using (var row = summary.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidDataException("Missing scan report.");
            data = Decode<ReportDto>(row.GetString(0));
            selected = row.GetBoolean(1) ? [] : null;
        }

        // Use the same Unicode case folding as the original Windows file-version keys.
        db.CreateFunction("path_key", (string path) => path.ToUpperInvariant(), isDeterministic: true);
        using var files = Sql(db, null, """
            SELECT f.file_id,f.path,f.size,f.mtime_ticks,f.kind,f.width,f.height,f.taken,f.duration,
                   f.sharpness,f.junk,f.reasons,f.companion,f.live,f.model,f.flagged,f.reason,
                   s.file_id IS NOT NULL, d.state, d.edited_path, p.new_size, p.new_mtime, p.width, p.height
            FROM report_files f
            LEFT JOIN selections s ON s.run_id=f.run_id AND s.file_id=f.file_id
            LEFT JOIN photo_replacements p ON p.path_key=path_key(f.path) AND p.old_size=f.size AND p.old_mtime=f.mtime_ticks
            LEFT JOIN file_decisions d ON d.path_key=path_key(f.path)
                AND d.size=COALESCE(p.new_size,f.size) AND d.mtime_ticks=COALESCE(p.new_mtime,f.mtime_ticks)
            WHERE f.run_id=$run ORDER BY f.file_id
            """, ("$run", runId));
        using var r = files.ExecuteReader();
        var decisions = new Dictionary<int, FileDecision>();
        while (r.Read())
        {
            var id = r.GetInt32(0);
            if (id != data.Files.Count) throw new InvalidDataException("Missing file in scan results.");
            var path = r.GetString(1);
            data.Files.Add(new FileDto(id, path, Path.GetFileName(path), Path.GetDirectoryName(path) ?? "", null,
                r.GetString(4), r.GetInt64(2), r.GetInt32(5), r.GetInt32(6), r.GetString(7), r.GetDouble(8),
                r.IsDBNull(9) ? null : r.GetDouble(9), r.GetDouble(10), Decode<string[]>(r.GetString(11)),
                r.IsDBNull(12) ? null : r.GetString(12), r.GetBoolean(13), r.GetInt64(3),
                r.IsDBNull(14) ? null : new PhotoReview(r.GetString(14), r.GetBoolean(15), r.GetString(16))));
            if (r.GetBoolean(17)) selected?.Add(id);
            if (!r.IsDBNull(18) || !r.IsDBNull(20))
            {
                var state = r.IsDBNull(18) ? ReviewState.Pending : Enum.Parse<ReviewState>(r.GetString(18));
                PhotoVersion? replacement = r.IsDBNull(20) ? null :
                    new PhotoVersion(r.GetInt64(20), r.GetInt64(21), r.GetInt32(22), r.GetInt32(23));
                decisions.Add(id, new(state, r.IsDBNull(19) ? null : r.GetString(19), replacement));
            }
        }
        return (data, selected?.ToArray(), decisions);
    }

    public void SaveSelection(string runId, IEnumerable<int> ids)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        SaveSelection(db, tx, runId, ids);
        tx.Commit();
    }

    private static void SaveSelection(SqliteConnection db, SqliteTransaction tx, string runId, IEnumerable<int> ids)
    {
        // An explicitly cleared selection must not bring back suggested duplicates on restart.
        using var clear = Sql(db, tx, """
            UPDATE runs SET has_selection=1 WHERE id=$run;
            DELETE FROM selections WHERE run_id=$run;
            """, ("$run", runId));
        clear.ExecuteNonQuery();
        using var insert = Sql(db, tx, "INSERT INTO selections(run_id,file_id) VALUES($run,$id)",
            ("$run", runId), ("$id", 0));
        foreach (var id in ids)
        {
            insert.Parameters["$id"].Value = id;
            insert.ExecuteNonQuery();
        }
    }

    private const string InsertNotJunk =
        "INSERT OR IGNORE INTO file_decisions(path_key,size,mtime_ticks) VALUES($path,$size,$mtime)";

    public void SaveDecision(string runId, FileDto file, FileDecision decision, IEnumerable<int> selection)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        SaveDecision(db, tx, file, decision);
        SaveSelection(db, tx, runId, selection);
        tx.Commit();
    }

    private static void SaveDecision(SqliteConnection db, SqliteTransaction tx, FileDto file, FileDecision decision)
    {
        using var cmd = Sql(db, tx, decision.State == ReviewState.Pending && decision.EditedPath is null
            ? "DELETE FROM file_decisions WHERE path_key=$path AND size=$size AND mtime_ticks=$mtime"
            : """
              INSERT INTO file_decisions(path_key,size,mtime_ticks,state,edited_path)
              VALUES($path,$size,$mtime,$state,$edit)
              ON CONFLICT(path_key,size,mtime_ticks) DO UPDATE SET state=excluded.state,edited_path=excluded.edited_path
              """, ("$path", file.Path.ToUpperInvariant()), ("$size", file.Size), ("$mtime", file.MTimeTicks),
            ("$state", decision.State.ToString()), ("$edit", decision.EditedPath));
        cmd.ExecuteNonQuery();
    }

    public void SaveReplacement(string runId, FileDto previous, PhotoVersion replacement, ReviewState state,
        IEnumerable<int> selection)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        // Keep every earlier snapshot one join away from the latest edit, even after repeated saves.
        using var update = Sql(db, tx, """
            UPDATE photo_replacements SET new_size=$size, new_mtime=$mtime, width=$width, height=$height
            WHERE path_key=$path AND new_size=$oldSize AND new_mtime=$oldMtime;
            INSERT OR REPLACE INTO photo_replacements(path_key,old_size,old_mtime,new_size,new_mtime,width,height)
            VALUES($path,$oldSize,$oldMtime,$size,$mtime,$width,$height);
            DELETE FROM analysis_cache WHERE path=$path;
            """, ("$path", previous.Path.ToUpperInvariant()), ("$oldSize", previous.Size), ("$oldMtime", previous.MTimeTicks),
            ("$size", replacement.Size), ("$mtime", replacement.MTimeTicks), ("$width", replacement.Width), ("$height", replacement.Height));
        update.ExecuteNonQuery();
        var current = previous with { Size = replacement.Size, MTimeTicks = replacement.MTimeTicks };
        SaveDecision(db, tx, current, new FileDecision(state));
        SaveSelection(db, tx, runId, selection);
        tx.Commit();
    }
}
