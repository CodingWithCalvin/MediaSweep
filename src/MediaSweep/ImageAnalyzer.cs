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

    internal static bool IsJpeg(string path) => JpegExtensions.Contains(Path.GetExtension(path));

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
        var settings = new MagickReadSettings { FrameCount = 1 };
        settings.SetDefine(MagickFormat.Jpeg, "size", $"{maxSide}x{maxSide}");

        var img = new MagickImage();
        if (onWarning is not null) img.Warning += (_, e) => onWarning(e.Message);
        try
        {
            ReadPhoto(img, path, settings, out fullW, out fullH);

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

    // Passing a filename lets native codecs memory-map the original. A bad sector then faults
    // the process before the scanner can catch it. Keep all source reads on a managed stream,
    // including the header read for JPEGs decoded at reduced resolution.
    private static void ReadPhoto(MagickImage image, string path, MagickReadSettings settings,
        out int width, out int height)
    {
        using var input = new PhotoStream(path);
        try
        {
            image.Read(input, settings);
            width = (int)image.Width;
            height = (int)image.Height;
            if (input.Failure is null && IsJpeg(path))
            {
                input.Position = 0;
                var info = new MagickImageInfo(input);
                width = (int)info.Width;
                height = (int)info.Height;
            }
        }
        catch (MagickException) when (input.Failure is not null)
        {
            throw input.Failure;
        }

        // A decoder may accept a short read and return a partially filled image.
        if (input.Failure is not null) throw input.Failure;
    }

    private sealed class PhotoStream(string path)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024)
    {
        // Magick.NET converts stream callback exceptions to end-of-input. Retain the original
        // I/O error and stop reading this file until the caller starts another scan.
        public IOException? Failure { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Failure is not null) return 0;
            try { return base.Read(buffer, offset, count); }
            catch (IOException ex)
            {
                Failure = ex;
                return 0;
            }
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
