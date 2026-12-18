using System.IO;

namespace MediaSweep.Desktop;

internal sealed partial class ScanStore
{
    public int PendingUndoCount(Run run) => Database.PendingUndoCount(run.Id);

    // A warning means the scan is gone from SQLite, but some report files could not be removed.
    public string? DeleteRun(Run run)
    {
        if (run.Status == "Scanning") throw new InvalidOperationException("Wait for the scan to finish or cancel it first.");
        if (run.Id is not { Length: 32 } || !Guid.TryParseExact(run.Id, "N", out _))
            throw new InvalidDataException("Invalid scan ID.");

        Database.DeleteRun(run.Id);
        var folder = Folder(run);
        try
        {
            // Only remove known report outputs. Never follow links, recurse into other folders,
            // or use source, quarantine or edited file paths from the scan.
            foreach (var path in new[] { Root, Path.Combine(Root, "runs"), folder })
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return $"The scan was deleted. Report files were kept because the folder uses a link.\n\n{folder}";
            }
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (file.Name is not ("report.html" or "analysis.csv" or FileScanner.ReportMarker)) continue;
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    return $"The scan was deleted. MediaSweep skipped a linked report file.\n\n{file.FullName}";
                file.Delete();
            }
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A cancelled or failed run may never have created its report folder.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The scan was deleted, but some report files may remain in {folder}.\n\n{ex.Message}";
        }
        return null;
    }
}

internal sealed partial class ScanDatabase
{
    internal int PendingUndoCount(string runId)
    {
        using var db = OpenConnection();
        using var cmd = Sql(db, null, """
            SELECT COUNT(*) FROM move_batches b JOIN move_entries e ON e.batch_id=b.id
            WHERE b.run_id=$run AND e.restored=0
            """, ("$run", runId));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    internal void DeleteRun(string runId)
    {
        // Foreign keys cascade to this run's report, selections and move journal in one transaction.
        using var db = OpenConnection();
        using var cmd = Sql(db, null, "DELETE FROM runs WHERE id=$run", ("$run", runId));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Scan history record not found.");
    }
}
