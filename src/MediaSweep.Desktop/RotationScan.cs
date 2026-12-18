using System.IO;
using System.Security.Cryptography;

namespace MediaSweep.Desktop;

internal sealed partial class ScanStore
{
    private static bool CanReview(MediaInfo file) =>
        !file.ReviewResolved && file.Kind == MediaKind.Image && file.Analyzed && file.Error is null;

    private void CheckRotations(ScanResults results, Run run, Action<ScanProgress> report, CancellationToken ct)
    {
        var photos = results.All.Where(CanReview).ToList();
        if (photos.Count == 0) return;
        const string stage = "Checking photo rotation";
        int checkedCount = 0, cached = 0, flagged = 0, failures = 0;
        var pending = new Dictionary<string, VisionFinding>();
        RotationDetector? detector = null;
        bool persist = true;
        void SaveCache()
        {
            if (!persist || pending.Count == 0) return;
            try { Database.SaveFindings(pending); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                persist = false;
                run.Log("Could not save the rotation cache. " + ex.Message);
            }
            pending.Clear();
        }

        try
        {
            report(new(stage, 0, photos.Count));
            var cache = Database.LoadFindings(RotationDetector.CacheVersion);
            foreach (var photo in photos)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Uniform frames have no useful orientation. Keep them for ordinary junk scoring.
                    if (photo.Quality is not { Contrast: < 2 })
                    {
                        var preview = ReviewPreview(results, photo, 224);
                        var key = RotationDetector.CacheVersion + "/" + Convert.ToHexString(SHA256.HashData(preview));
                        if (cache.TryGetValue(key, out var finding)) cached++;
                        else
                        {
                            detector ??= new RotationDetector(run.Options.Threads);
                            cache[key] = finding = detector.Inspect(preview);
                            if (persist) pending[key] = finding;
                            if (pending.Count >= 100) SaveCache();
                        }
                        if (finding.Flagged)
                        {
                            photo.Review = new PhotoReview(RotationDetector.Name, true, finding.Reason);
                            flagged++;
                        }
                    }
                    checkedCount++;
                }
                catch (Exception ex) when (photo.Error is not null || ex is ImageMagick.MagickException or FileNotFoundException or UnauthorizedAccessException)
                {
                    if (++failures <= 5) run.Log($"Skipped rotation for {Path.GetFileName(photo.Path)} · {ex.Message}");
                }
                report(new(stage, checkedCount + failures, photos.Count));
            }
            if (failures > 0) run.Warn($"Rotation check skipped {failures:N0} photos. See Progress for details.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.Warn($"Rotation check stopped after {checkedCount:N0} of {photos.Count:N0} photos. {ex.GetBaseException().Message}");
        }
        finally
        {
            detector?.Dispose();
            SaveCache();
            run.Log($"Rotation · {checkedCount:N0} checked · {cached:N0} cached · {flagged:N0} to rotate");
        }
    }
}
