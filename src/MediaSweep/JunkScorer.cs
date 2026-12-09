namespace MediaSweep;

/// <summary>
/// Heuristic "is this an accidental / unusable shot?" score in 0..1, with human-readable reasons.
/// Individual signals are combined as independent probabilities: 1 - Π(1 - p).
/// Thresholds are for the ~640px working resolution used by the analyzers; see analysis.csv to tune.
/// </summary>
public static class JunkScorer
{
    /// <summary>Laplacian variance of the 2nd-sharpest tile below which there is no crisp detail anywhere.</summary>
    public const double NoDetail = 20;

    /// <summary>Fine/coarse edge-energy ratio. Real photos measured ≥ 0.28; Gaussian-blurred ≈ 0.11.</summary>
    public const double OutOfFocus = 0.15;
    public const double SoftFocus = 0.22;

    /// <summary>Weakest/strongest directional energy. Real photos measured ≥ 0.25; motion-blurred ≈ 0.12.</summary>
    public const double MotionBlur = 0.17;

    /// <summary>A similar shot this much sharper means this one is the blurry take.</summary>
    public const double RelativeBlur = 0.25;

    public static JunkResult Score(MediaInfo m)
    {
        if (!m.Analyzed) return new JunkResult(0, []);
        return m.Kind == MediaKind.Image ? ScoreImage(m) : ScoreVideo(m);
    }

    public static bool IsBlack(FrameQuality q) => q.P99 < 35;

    public static bool IsWhite(FrameQuality q) => q.P01 > 235;

    public static bool IsBlank(FrameQuality q) => q.P95 - q.P05 < 25;

    /// <summary>Same texture in every part of the frame and no real scene layout: carpet, wall, ceiling, lawn, finger.</summary>
    public static bool IsFeatureless(FrameQuality q) =>
        (q.TextureCv < 0.3 && q.Structure < 35) || (q.TextureCv < 0.2 && q.Structure < 50);

    public static bool IsFlatish(FrameQuality q) => q.TextureCv < 0.38 && q.Structure < 30;

    public static bool IsBlurry(FrameQuality q) => q.Sharpness < NoDetail || q.Detail < OutOfFocus || IsMotionBlurred(q);

    private static bool IsMotionBlurred(FrameQuality q) => q.Sharpness >= NoDetail && q.MotionRatio < MotionBlur && !IsBlank(q);

    /// <summary>Uniform/black frames make every such photo "match" every other one, so keep them out of similarity grouping.</summary>
    public static bool UsableForMatching(FrameQuality q) => !IsBlack(q) && !IsWhite(q) && !IsBlank(q) && !IsFeatureless(q);

    /// <summary>Adds one more signal to an existing result (e.g. "blurrier than its burst sibling").</summary>
    public static JunkResult With(JunkResult? r, double p, string why)
    {
        r ??= new JunkResult(0, []);
        if (r.Reasons.Contains(why)) return r;
        return new JunkResult(Math.Round(1 - (1 - r.Score) * (1 - p), 3), [.. r.Reasons, why]);
    }

    private static JunkResult ScoreImage(MediaInfo m)
    {
        var q = m.Quality!;
        var parts = new List<(double P, string Why)>();
        if (m.Damaged) parts.Add((0.9, "Damaged file (only partly readable)"));

        if (IsBlack(q)) return Combine([.. parts, (0.97, "Almost completely black")]);
        if (IsWhite(q)) return Combine([.. parts, (0.95, "Almost completely white")]);

        if (q.P95 < 80 && q.MeanLuma < 45) parts.Add((0.6, "Very dark"));
        else if (q.P05 > 220) parts.Add((0.7, "Overexposed"));
        else if (q.P05 > 190) parts.Add((0.45, "Washed out"));
        if (IsBlank(q)) parts.Add((0.6, "Blank: almost no detail"));

        if (q.Sharpness < NoDetail) parts.Add((0.55, "No sharp detail anywhere"));
        else if (q.Detail < OutOfFocus) parts.Add((0.65, "Out of focus"));
        else if (q.Detail < SoftFocus) parts.Add((0.35, "Slightly out of focus"));
        if (IsMotionBlurred(q)) parts.Add((0.55, "Motion blur"));

        if (IsFeatureless(q)) parts.Add((0.6, "Featureless surface (floor, wall, ceiling?)"));
        else if (IsFlatish(q)) parts.Add((0.3, "Little subject matter"));

        if (Math.Max(m.Width, m.Height) < 200) parts.Add((0.15, "Tiny image"));

        return Combine(parts);
    }

    private static JunkResult ScoreVideo(MediaInfo m)
    {
        var frames = m.Frames ?? [];
        var parts = new List<(double P, string Why)>();
        if (frames.Length > 0)
        {
            double n = frames.Length;
            double black = frames.Count(IsBlack) / n;
            double featureless = frames.Count(f => !IsBlack(f) && (IsFeatureless(f) || IsBlank(f))) / n;
            double blurry = frames.Count(f => !IsBlack(f) && IsBlurry(f)) / n;

            if (black >= 0.75) parts.Add((0.9, "Mostly black (pocket or covered lens?)"));
            else if (black >= 0.4) parts.Add((0.4, "Partly black"));

            if (featureless >= 0.75) parts.Add((0.55, "Featureless (floor, ceiling?)"));
            if (blurry >= 0.8) parts.Add((0.45, "Blurry throughout"));
        }

        if (m.DurationSec < 2.0 && m.LivePhotoImage is null)
        {
            parts.Add((0.55, "Very short (accidental tap?)"));
        }

        return Combine(parts);
    }

    private static JunkResult Combine(List<(double P, string Why)> parts)
    {
        double keep = 1;
        foreach (var (p, _) in parts) keep *= 1 - p;
        return new JunkResult(Math.Round(1 - keep, 3), parts.OrderByDescending(p => p.P).Select(p => p.Why).ToList());
    }
}
