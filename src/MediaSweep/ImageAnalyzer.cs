using System.Globalization;
using ImageMagick;

namespace MediaSweep;

/// <summary>Decodes photos (incl. HEIC/RAW via ImageMagick) at reduced size and measures them.</summary>
public static class ImageAnalyzer
{
    public const int WorkSize = 640;

    private static readonly HashSet<string> JpegExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif",
    };

    static ImageAnalyzer()
    {
        // We parallelise across files; stop ImageMagick from also spinning up threads per image.
        ResourceLimits.Thread = 1;
    }

    public static void Analyze(MediaInfo m)
    {
        bool damaged = false;
        using var img = Load(m.Path, WorkSize, out int fullW, out int fullH, out var takenAt, w => damaged |= LooksDamaged(w));
        m.Width = fullW;
        m.Height = fullH;
        m.TakenAt = takenAt;
        m.Damaged = damaged;

        var rgb = img.ToByteArray(MagickFormat.Rgb);
        var q = ImageMetrics.Analyze(rgb, (int)img.Width, (int)img.Height, out var hash, out var sig);
        m.PHash = hash;
        m.ColorSig = sig;
        m.Quality = q;
        m.Analyzed = true;
        m.Error = null;
    }

    /// <summary>Upright, reduced image for the desktop viewer and local model. Never written to disk.</summary>
    public static byte[] Preview(string path, int maxSide)
    {
        using var img = Load(path, maxSide, out _, out _, out _);
        img.Strip();
        img.Quality = 86;
        return img.ToByteArray(MagickFormat.Jpeg);
    }

    /// <summary>
    /// Reads an image upright, flattened to sRGB 8-bit, and no larger than <paramref name="maxSide"/>.
    /// JPEGs are decoded with DCT scaling, which is several times faster than a full decode.
    /// </summary>
    private static MagickImage Load(string path, int maxSide, out int fullW, out int fullH, out DateTime? takenAt, Action<string>? onWarning = null)
    {
        var settings = new MagickReadSettings();
        settings.SetDefine(MagickFormat.Jpeg, "size", $"{maxSide}x{maxSide}");

        var img = new MagickImage();
        if (onWarning is not null) img.Warning += (_, e) => onWarning(e.Message);
        try
        {
            img.Read(path, settings);
            fullW = (int)img.Width;
            fullH = (int)img.Height;

            if (JpegExtensions.Contains(Path.GetExtension(path)))
            {
                // The size hint means the decoded image is already scaled; ping the header for real dimensions.
                var info = new MagickImageInfo(path);
                fullW = (int)info.Width;
                fullH = (int)info.Height;
            }

            takenAt = ReadTakenAt(img);

            var orientation = img.Orientation;
            img.AutoOrient();
            if (orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom)
            {
                (fullW, fullH) = (fullH, fullW);
            }

            if (img.HasAlpha)
            {
                img.BackgroundColor = MagickColors.White;
                img.Alpha(AlphaAction.Remove);
            }

            if (img.ColorSpace != ColorSpace.sRGB && img.ColorSpace != ColorSpace.Gray)
            {
                img.ColorSpace = ColorSpace.sRGB;
            }

            img.Depth = 8;
            img.Resize(new MagickGeometry((uint)maxSide, (uint)maxSide) { Greater = true });
            return img;
        }
        catch
        {
            img.Dispose();
            throw;
        }
    }

    /// <summary>ImageMagick happily decodes half a JPEG (grey fill); its warnings tell us the file is actually broken.</summary>
    private static bool LooksDamaged(string warning) =>
        warning.Contains("Premature end", StringComparison.OrdinalIgnoreCase) ||
        warning.Contains("Corrupt", StringComparison.OrdinalIgnoreCase) ||
        warning.Contains("truncat", StringComparison.OrdinalIgnoreCase) ||
        warning.Contains("insufficient image data", StringComparison.OrdinalIgnoreCase);

    private static DateTime? ReadTakenAt(MagickImage img)
    {
        var exif = img.GetExifProfile();
        if (exif is null) return null;

        var raw = exif.GetValue(ExifTag.DateTimeOriginal)?.Value ?? exif.GetValue(ExifTag.DateTime)?.Value;
        if (raw is null) return null;

        return DateTime.TryParseExact(raw.Trim('\0', ' '), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            ? dt
            : null;
    }
}
