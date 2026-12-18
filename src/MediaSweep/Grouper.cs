using System.Text.RegularExpressions;

namespace MediaSweep;

public sealed record ExactGroup(MediaInfo Keep, IReadOnlyList<MediaInfo> Items)
{
    public long Wasted => Items.Where(i => !ReferenceEquals(i, Keep)).Sum(i => i.Size);
}

/// <param name="Distance">Perceptual-hash bits that differ from the keeper (0 = same picture).</param>
/// <param name="ColorDistance">Mean colour difference from the keeper (0-255); re-saved copies are ~0-3, edits/filters higher.</param>
public sealed record SimilarMember(MediaInfo Item, int Distance, double ColorDistance);

public sealed record SimilarGroup(MediaInfo Keep, IReadOnlyList<SimilarMember> Items);

/// <summary>Turns per-file fingerprints into duplicate groups and picks the copy worth keeping.</summary>
public static partial class Grouper
{
    /// <summary>Max mean difference (0-255) of the 4x4 colour grid for two photos to count as the same shot.</summary>
    private const double MaxColorDistance = 28;

    public static List<ExactGroup> ExactDuplicates(IEnumerable<MediaInfo> items) =>
        items.Where(m => m.FullHash is not null)
            .GroupBy(m => m.FullHash!)
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var keep = g.OrderBy(m => LooksLikeCopy(m.Path) ? 1 : 0)
                    .ThenBy(m => m.Path.Length)
                    .ThenBy(m => m.MTimeTicks)
                    .ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                    .First();
                var ordered = g.OrderByDescending(m => ReferenceEquals(m, keep)).ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToList();
                return new ExactGroup(keep, ordered);
            })
            .OrderByDescending(g => g.Wasted)
            .ToList();

    public static List<SimilarGroup> SimilarImages(IReadOnlyList<MediaInfo> candidates, int threshold, CancellationToken ct = default)
    {
        return Cluster(candidates, (a, b) =>
        {
            int d = ImageMetrics.Hamming(a.PHash, b.PHash);
            if (d > threshold) return null;
            if (!AspectClose(a, b)) return null;
            if (ImageMetrics.ColorDistance(a.ColorSig, b.ColorSig) > MaxColorDistance) return null;
            return d;
        }, ct);
    }

    public static List<SimilarGroup> SimilarVideos(IReadOnlyList<MediaInfo> candidates, int threshold, CancellationToken ct = default)
    {
        return Cluster(candidates, (a, b) =>
        {
            if (a.FrameHashes is null || b.FrameHashes is null || a.FrameHashes.Length != b.FrameHashes.Length) return null;
            double longer = Math.Max(a.DurationSec, b.DurationSec);
            if (Math.Abs(a.DurationSec - b.DurationSec) > Math.Max(1.0, longer * 0.03)) return null;
            if (!AspectClose(a, b)) return null;

            double total = 0;
            for (int i = 0; i < a.FrameHashes.Length; i++) total += ImageMetrics.Hamming(a.FrameHashes[i], b.FrameHashes[i]);
            int avg = (int)Math.Round(total / a.FrameHashes.Length);
            return avg <= threshold ? avg : null;
        }, ct);
    }

    /// <summary>Higher is better: resolution first, then focus, then file size. Used to pick the copy to keep.</summary>
    public static double KeepScore(MediaInfo m)
    {
        double sharp = m.Kind == MediaKind.Image
            ? m.Quality?.Sharpness ?? 0
            : m.Frames is { Length: > 0 } f ? f.Select(x => x.Sharpness).Order().ElementAt(f.Length / 2) : 0;

        double s = Math.Log2(Math.Max(1, m.Pixels));
        s += 0.35 * Math.Log2(1 + sharp);
        s += 0.05 * Math.Log2(Math.Max(1, m.Size));
        if (m.Kind == MediaKind.Video) s += 0.5 * Math.Log2(1 + m.DurationSec);
        if (m.Junk is { Score: >= 0.5 }) s -= 1;
        if (LooksLikeCopy(m.Path)) s -= 0.5;
        if (m.Kind == MediaKind.Image && m.TakenAt is not null) s += 0.3; // camera originals carry EXIF; exports often don't
        return s;
    }

    public static bool LooksLikeCopy(string path) => CopyName().IsMatch(Path.GetFileNameWithoutExtension(path));

    private static List<SimilarGroup> Cluster(IReadOnlyList<MediaInfo> items, Func<MediaInfo, MediaInfo, int?> match, CancellationToken ct)
    {
        int n = items.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        var gate = new Lock();

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        Parallel.For(0, n, new ParallelOptions { CancellationToken = ct }, i =>
        {
            List<int>? hits = null;
            var a = items[i];
            for (int j = i + 1; j < n; j++)
            {
                if (match(a, items[j]) is not null) (hits ??= []).Add(j);
            }

            if (hits is null) return;
            lock (gate)
            {
                foreach (var j in hits)
                {
                    int ra = Find(i), rb = Find(j);
                    if (ra != rb) parent[rb] = ra;
                }
            }
        });

        var groups = new List<SimilarGroup>();
        foreach (var comp in Enumerable.Range(0, n).GroupBy(Find).Where(g => g.Count() > 1))
        {
            ct.ThrowIfCancellationRequested();
            var members = comp.Select(i => items[i]).ToList();
            var keep = members.MaxBy(KeepScore)!;
            var withDist = members
                .Select(m => ReferenceEquals(m, keep)
                    ? new SimilarMember(m, 0, 0)
                    : new SimilarMember(m, match(keep, m) ?? match(m, keep) ?? Distance(keep, m), Math.Round(ImageMetrics.ColorDistance(keep.ColorSig, m.ColorSig), 1)))
                .OrderBy(x => x.Distance)
                .ThenBy(x => x.Item.TakenAt ?? x.Item.Modified)
                .ToList();
            groups.Add(new SimilarGroup(keep, withDist));
        }

        return groups.OrderByDescending(g => g.Items.Count).ThenBy(g => g.Keep.TakenAt ?? g.Keep.Modified).ToList();
    }

    /// <summary>Raw fingerprint distance for members joined through a chain (not directly within threshold of the keeper).</summary>
    private static int Distance(MediaInfo a, MediaInfo b)
    {
        if (a.FrameHashes is { } fa && b.FrameHashes is { } fb && fa.Length == fb.Length)
        {
            return (int)Math.Round(fa.Zip(fb).Average(p => ImageMetrics.Hamming(p.First, p.Second)));
        }

        return ImageMetrics.Hamming(a.PHash, b.PHash);
    }

    private static bool AspectClose(MediaInfo a, MediaInfo b)
    {
        if (a.Width == 0 || a.Height == 0 || b.Width == 0 || b.Height == 0) return true;
        double ra = (double)a.Width / a.Height, rb = (double)b.Width / b.Height;
        return Math.Abs(Math.Log(ra / rb)) < 0.08;
    }

    [GeneratedRegex(@"(?i)( - copy( \(\d+\))?$|^copy of |[ _-]copy$| \(\d+\)$)")]
    private static partial Regex CopyName();
}
