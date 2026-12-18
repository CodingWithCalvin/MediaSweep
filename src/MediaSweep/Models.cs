namespace MediaSweep;

public enum MediaKind
{
    Image,
    Video,
}

/// <summary>Everything we learn about one file. Persisted in the cache so re-runs only analyse new/changed files.</summary>
public sealed class MediaInfo
{
    /// <summary>Bump when analysis output changes so stale cache entries are recomputed.</summary>
    public const int CurrentVersion = 2;

    public string Path { get; set; } = "";
    public MediaKind Kind { get; set; }
    public long Size { get; set; }
    public long MTimeTicks { get; set; }
    public int Version { get; set; } = CurrentVersion;

    // Byte-level identity (only computed when another file has the same size).
    public string? QuickHash { get; set; }
    public string? FullHash { get; set; }

    // Visual analysis.
    public bool Analyzed { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime? TakenAt { get; set; }
    public double DurationSec { get; set; }
    public ulong PHash { get; set; }
    public ulong[]? FrameHashes { get; set; }
    public byte[]? ColorSig { get; set; }
    public FrameQuality? Quality { get; set; }
    public FrameQuality[]? Frames { get; set; }
    /// <summary>Decoded, but the decoder reported truncation/corruption.</summary>
    public bool Damaged { get; set; }
    public string? Error { get; set; }

    // Computed per run (not cached).
    [System.Text.Json.Serialization.JsonIgnore] public string? LivePhotoImage { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string? LivePhotoVideo { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public JunkResult? Junk { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public PhotoReview? Review { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ReviewResolved { get; set; }

    [System.Text.Json.Serialization.JsonIgnore] public DateTime Modified => new(MTimeTicks, DateTimeKind.Utc);
    [System.Text.Json.Serialization.JsonIgnore] public long Pixels => (long)Width * Height;
}

/// <summary>Quality measurements for one photo or one video frame (working resolution ~640px).</summary>
public sealed class FrameQuality
{
    /// <summary>Laplacian variance of the second-sharpest tile. Low = little fine detail anywhere.</summary>
    public double Sharpness { get; set; }
    public double MeanLuma { get; set; }
    /// <summary>Std-dev of luminance.</summary>
    public double Contrast { get; set; }
    public int P01 { get; set; }
    public int P05 { get; set; }
    public int P95 { get; set; }
    public int P99 { get; set; }
    /// <summary>How different the tiles are in brightness/colour. Low = one flat surface.</summary>
    public double Structure { get; set; }
    /// <summary>Coefficient of variation of texture energy across tiles. Low = same texture everywhere.</summary>
    public double TextureCv { get; set; }
    /// <summary>Weakest / strongest directional detail energy. Near 0 = smeared in one direction (motion blur).</summary>
    public double MotionRatio { get; set; }
    /// <summary>Edge energy at full vs half working resolution. Low = edges are soft (out of focus).</summary>
    public double Detail { get; set; }
}

public sealed record JunkResult(double Score, IReadOnlyList<string> Reasons);

/// <summary>Optional second opinion. Never changes the heuristic score or selects a file.</summary>
public sealed record PhotoReview(string Model, bool Flagged, string Reason);
