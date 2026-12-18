using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal sealed record PhotoSource(byte[] Pixels, PhotoFormat? Original);
internal readonly record struct PhotoVersion(long Size, long MTimeTicks, int Width, int Height);

internal sealed record PhotoFormat(string Name, MagickFormat Encoder, params string[] Extensions)
{
    // Only expose still-photo formats with a working writer in the installed Magick.NET build.
    private static readonly PhotoFormat[] Formats =
    [
        new("JPEG", MagickFormat.Jpeg, ".jpg", ".jpeg", ".jpe", ".jfif"),
        new("PNG", MagickFormat.Png, ".png"),
        new("WebP", MagickFormat.WebP, ".webp"),
        new("TIFF", MagickFormat.Tiff, ".tif", ".tiff"),
        new("BMP", MagickFormat.Bmp, ".bmp"),
        new("GIF", MagickFormat.Gif, ".gif"),
        new("AVIF", MagickFormat.Avif, ".avif"),
        new("HEIC", MagickFormat.Heic, ".heic", ".heif")
    ];

    public static readonly PhotoFormat[] Writable = Formats
        .Where(format => MagickFormatInfo.Create(format.Encoder)?.SupportsWriting == true).ToArray();

    public bool Matches(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    public string ExtensionFor(string path) => Matches(path) ? Path.GetExtension(path) : Extensions[0];
    public string Filter => $"{Name} image|{string.Join(';', Extensions.Select(ext => "*" + ext))}";

    public static PhotoFormat? Original(string path, MagickFormat detected)
    {
        // A RAW file can decode as a TIFF or an embedded JPEG. Never label a conversion as RAW.
        if (!Formats.Any(f => f.Matches(path))) return null;
        var format = detected switch
        {
            MagickFormat.Jpg => MagickFormat.Jpeg,
            MagickFormat.Bmp2 or MagickFormat.Bmp3 => MagickFormat.Bmp,
            MagickFormat.Tif or MagickFormat.Tiff64 => MagickFormat.Tiff,
            MagickFormat.Gif87 => MagickFormat.Gif,
            MagickFormat.Heif => MagickFormat.Heic,
            MagickFormat.Png00 or MagickFormat.Png8 or MagickFormat.Png24 or MagickFormat.Png32
                or MagickFormat.Png48 or MagickFormat.Png64 => MagickFormat.Png,
            _ => detected
        };
        return Writable.FirstOrDefault(f => f.Encoder == format);
    }
}

/// <summary>Crop coordinates refer to the upright photo after clockwise quarter turns.</summary>
internal sealed record PhotoEdits(int QuarterTurns = 0, double Brightness = 0, double Contrast = 0,
    double Saturation = 0, Rect? Crop = null)
{
    public static PhotoSource LoadPreview(FileDto file)
    {
        using var image = Load(file);
        var original = PhotoFormat.Original(file.Path, image.Format);
        image.Resize(new MagickGeometry(1600, 1600) { Greater = true });
        image.ResetPage();
        return new(image.ToByteArray(MagickFormat.Png32), original);
    }

    public BitmapSource Preview(PhotoSource source)
    {
        // Every slider update starts from the same lossless, orientation-correct source.
        using var image = new MagickImage(source.Pixels);
        Apply(image);
        int width = (int)image.Width, height = (int)image.Height;
        using var pixels = image.GetPixels();
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            pixels.ToByteArray(PixelMapping.BGRA)!, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public (int Width, int Height) Dimensions(int originalWidth, int originalHeight)
    {
        var area = CropArea(originalWidth, originalHeight);
        return (area.Width, area.Height);
    }

    private Int32Rect CropArea(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (QuarterTurns % 2 != 0) (width, height) = (height, width);
        if (Crop is not { } rect) return new Int32Rect(0, 0, width, height);
        const double epsilon = 1e-9; // Allow rounding at the right and bottom edges.
        if (!(rect.Width > 0 && rect.Height > 0 && rect.Left >= 0 && rect.Top >= 0 &&
              rect.Right <= 1 + epsilon && rect.Bottom <= 1 + epsilon))
            throw new ArgumentException("Choose a crop inside the photo.");

        static int Edge(double coordinate, int size) => (int)Math.Round(coordinate * size, MidpointRounding.AwayFromZero);
        int x = Math.Min(width - 1, Edge(rect.Left, width));
        int y = Math.Min(height - 1, Edge(rect.Top, height));
        int right = Math.Clamp(Edge(rect.Right, width), x + 1, width);
        int bottom = Math.Clamp(Edge(rect.Bottom, height), y + 1, height);
        return new Int32Rect(x, y, right - x, bottom - y);
    }

    private void Apply(IMagickImage<byte> image)
    {
        static bool Valid(double value) => value is >= -100 and <= 100;
        if (!Valid(Brightness) || !Valid(Contrast) || !Valid(Saturation))
            throw new ArgumentException("Use adjustments between −100 and 100.");
        var area = CropArea((int)image.Width, (int)image.Height);
        if (QuarterTurns % 4 != 0) image.Rotate(90 * (QuarterTurns % 4));
        image.ResetPage();
        if (Crop.HasValue)
        {
            image.Crop(new MagickGeometry(area.X, area.Y, (uint)area.Width, (uint)area.Height));
            image.ResetPage();
        }
        if (Brightness != 0 || Contrast != 0)
            image.BrightnessContrast(new Percentage(Brightness), new Percentage(Contrast), Channels.RGB);
        if (Saturation != 0) image.Modulate(new Percentage(100), new Percentage(100 + Saturation));
    }

    public void SaveCopy(FileDto file, string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || Path.GetFileName(destination).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Choose a full file path for the edited copy.");
        var path = Path.GetFullPath(destination);
        var format = PhotoFormat.Writable.FirstOrDefault(f => f.Matches(path))?.Encoder
            ?? throw new ArgumentException("Choose a supported photo format for the edited copy.");
        if (path.Equals(file.Path, StringComparison.OrdinalIgnoreCase) || Path.Exists(path))
            throw new IOException("Choose a new filename for the edited copy.");

        using var image = Load(file);
        Apply(image);
        var temporary = Encode(image, path, format);
        try { File.Move(temporary, path, overwrite: false); }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    public PhotoVersion SaveOriginal(FileDto file)
    {
        if (QuarterTurns % 4 == 0 && Crop is null && Brightness == 0 && Contrast == 0 && Saturation == 0)
            throw new InvalidOperationException("Make an edit before replacing the original.");

        using var image = Load(file, preserveProfiles: true);
        var original = PhotoFormat.Original(file.Path, image.Format);
        if (original is null || !original.Matches(file.Path))
            throw new NotSupportedException("The file type and original encoder must match. Save a copy instead.");
        Apply(image);
        // Preserve capture data, but don't let an embedded preview or EXIF rotation undo the edit.
        if (image.GetExifProfile() is { } exif)
        {
            exif.RemoveThumbnail();
            exif.SetValue(ExifTag.Orientation, (ushort)1);
            exif.RemoveValue(ExifTag.ImageWidth);
            exif.RemoveValue(ExifTag.ImageLength);
            exif.SetValue(ExifTag.PixelXDimension, new Number(image.Width));
            exif.SetValue(ExifTag.PixelYDimension, new Number(image.Height));
            image.SetProfile(exif);
        }

        var temporary = Encode(image, file.Path, original.Encoder);
        try
        {
            // Decode the completed file before making the only copy of the photo depend on it.
            using (var input = File.OpenRead(temporary))
            using (var saved = new MagickImage(input))
            {
                if (PhotoFormat.Original(file.Path, saved.Format) != original || saved.Width != image.Width ||
                    saved.Height != image.Height || saved.Orientation is not (Orientation.Undefined or Orientation.TopLeft))
                    throw new IOException("The saved image did not match the expected format, dimensions or orientation.");
            }

            var staged = new FileInfo(temporary);
            if (staged.LastWriteTimeUtc.Ticks == file.MTimeTicks)
            {
                // Coarse filesystem timestamps can otherwise give two versions the same scan key.
                staged.LastWriteTimeUtc = staged.LastWriteTimeUtc.AddSeconds(2);
                staged.Refresh();
                if (staged.LastWriteTimeUtc.Ticks == file.MTimeTicks)
                    throw new IOException("Unable to give the edit a distinct file timestamp.");
            }
            var version = new PhotoVersion(staged.Length, staged.LastWriteTimeUtc.Ticks, (int)image.Width, (int)image.Height);

            // Recheck the target after encoding. Permit the atomic rename but deny concurrent writes.
            using var guard = OpenOriginal(file, FileShare.Read | FileShare.Delete);
            File.Replace(temporary, file.Path, destinationBackupFileName: null);
            return version;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static string Encode(IMagickImage<byte> image, string path, MagickFormat format)
    {
        if (format == MagickFormat.Jpeg)
        {
            if (image.HasAlpha)
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }
            image.Quality = 95;
        }
        else if (format == MagickFormat.WebP) image.Quality = 100;
        else if (format is MagickFormat.Avif or MagickFormat.Heic) image.Quality = 95;

        // Stage beside the target so publication never requires a cross-volume copy.
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".mediasweep-{Guid.NewGuid():N}.partial");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                image.Write(output, format);
                output.Flush(flushToDisk: true);
            }
            return temporary;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static FileStream OpenOriginal(FileDto file, FileShare sharing)
    {
        if (file.Kind != "image" || !Path.IsPathFullyQualified(file.Path))
            throw new ArgumentException("Choose a scanned photo to edit.");
        var info = new FileInfo(file.Path);
        if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.Offline))
            throw new IOException("The original photo is missing, linked or offline.");
        var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, sharing);
        try
        {
            if (input.Length == file.Size && File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks == file.MTimeTicks)
                return input;
            throw new IOException("The photo has changed since this scan. Scan it again before editing.");
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private static IMagickImage<byte> Load(FileDto file, bool preserveProfiles = false)
    {
        using var input = OpenOriginal(file, FileShare.Read);
        RejectAnimatedPng(input);
        using var frames = new MagickImageCollection(input, new MagickReadSettings { FrameCount = 2 });
        if (frames.Count != 1) throw new NotSupportedException("Choose a single-frame photo. Animations and multi-page files cannot be edited.");
        var image = frames[0];
        image.AutoOrient();
        image.ResetPage();
        if (image.GetColorProfile() is not null) image.TransformColorSpace(ColorProfiles.SRGB);
        image.ColorSpace = ColorSpace.sRGB;
        if (!preserveProfiles) image.Strip();
        image.Orientation = Orientation.TopLeft;
        return image.Clone();
    }

    // Some PNG readers expose only the default frame. The APNG animation control chunk precedes IDAT.
    private static void RejectAnimatedPng(Stream input)
    {
        Span<byte> header = stackalloc byte[8];
        if (input.ReadAtLeast(header, 8, throwOnEndOfStream: false) == 8 &&
            header[0] == 0x89 && header[1..].SequenceEqual("PNG\r\n\u001a\n"u8))
        {
            while (input.ReadAtLeast(header, 8, throwOnEndOfStream: false) == 8)
            {
                if (header[4..].SequenceEqual("IDAT"u8)) break;
                if (header[4..].SequenceEqual("acTL"u8)) throw new NotSupportedException("Animated PNGs cannot be edited.");
                input.Seek(BinaryPrimitives.ReadUInt32BigEndian(header) + 4L, SeekOrigin.Current);
            }
        }
        input.Position = 0;
    }
}
