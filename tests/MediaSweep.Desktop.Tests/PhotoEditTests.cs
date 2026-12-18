using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using ImageMagick;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop.Tests;

internal static class PhotoEditTests
{
    public static void Run(string work)
    {
        var source = Path.Combine(work, "Original.png");
        using (var photo = new MagickImage(MagickColors.Red, 2000, 1000))
        using (var half = new MagickImage(MagickColors.Blue, 1000, 1000))
        {
            photo.Composite(half, 1000, 0, CompositeOperator.Over);
            photo.Write(source);
        }
        var original = File.ReadAllBytes(source);
        var file = Scanned(source);
        var preview = PhotoEdits.LoadPreview(file);
        Check(preview.Original?.Encoder == MagickFormat.Png, "Default to the detected PNG format.");
        var edits = new PhotoEdits(QuarterTurns: 1, Crop: new Rect(0.1, 0.5, 0.8, 0.5));
        var result = edits.Preview(preview);
        Check(result.IsFrozen && result.PixelWidth == 640 && result.PixelHeight == 800 &&
              Center(result)[0] > 245, "The bottom half after clockwise rotation must be blue.");
        var destination = Path.Combine(work, "Cropped.png");
        edits.SaveCopy(file, destination);
        using (var saved = new MagickImage(destination))
        {
            // Read decoded channels even if the PNG encoder used a 1-bit palette.
            using var pixels = saved.GetPixels();
            var center = pixels.GetPixel(400, 500).ToColor()!;
            Check(edits.Dimensions(2000, 1000) == (800, 1000) && saved.Width == 800 && saved.Height == 1000 &&
                  center.B > 245 && center.R < 10, "Apply the preview crop to full-resolution pixels.");
        }

        var gray = Center((edits with { Saturation = -100 }).Preview(preview));
        Check(gray[0] == gray[1] && gray[1] == gray[2], "Removing saturation must produce gray.");
        Check(Center((edits with { Brightness = 30 }).Preview(preview))[2] > 0 &&
              Center((edits with { Contrast = -40 }).Preview(preview))[0] < 255,
            "Brightness and contrast must each affect the preview.");
        Reject<IOException>(() => edits.SaveCopy(file, source));
        Reject<IOException>(() => new PhotoEdits().SaveCopy(file, destination));
        Reject<IOException>(() => edits.SaveCopy(file with { Size = file.Size + 1 }, Path.Combine(work, "stale.jpg")));
        Reject<IOException>(() => PhotoEdits.LoadPreview(file with { MTimeTicks = file.MTimeTicks + 1 }));
        Reject<ArgumentException>(() => (edits with { Crop = new Rect(0.5, 0, 1, 1) }).SaveCopy(file, Path.Combine(work, "bad.jpg")));
        Check(File.ReadAllBytes(source).SequenceEqual(original) && Directory.GetFiles(work).Length == 2,
            "Preserve the original and leave no partial exports.");

        var camera = Path.Combine(work, "Camera.jpg");
        using (var photo = new MagickImage(MagickColors.Orange, 96, 48))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            photo.SetProfile(exif);
            photo.Orientation = Orientation.RightTop;
            photo.Write(camera);
        }
        var upright = new PhotoEdits();
        var oriented = upright.Preview(PhotoEdits.LoadPreview(Scanned(camera)));
        Check(oriented.PixelWidth == 48 && oriented.PixelHeight == 96, "Apply EXIF orientation before editing.");
        var jpeg = Path.Combine(work, "Upright.jpeg");
        upright.SaveCopy(Scanned(camera), jpeg);
        var jpegSource = PhotoEdits.LoadPreview(Scanned(jpeg));
        Check(jpegSource.Original?.ExtensionFor(jpeg) == ".jpeg" && jpegSource.Original.ExtensionFor("PHOTO.JPE") == ".JPE",
            "Preserve the original JPEG extension, including aliases.");
        using (var saved = new MagickImage(jpeg))
        {
            saved.AutoOrient();
            Check(saved.Width == 48 && saved.Height == 96, "Reopening the edited JPEG must not rotate it again.");
        }

        var transparent = Path.Combine(work, "Transparent.png");
        using (var photo = new MagickImage(MagickColors.Transparent, 32, 16)) photo.Write(transparent);
        var png = Path.Combine(work, "Alpha.png");
        var matte = Path.Combine(work, "Matte.jpg");
        upright.SaveCopy(Scanned(transparent), png);
        upright.SaveCopy(Scanned(transparent), matte);
        using (var saved = new MagickImage(png))
        using (var pixels = saved.GetPixels())
            Check(pixels.GetPixel(0, 0).ToColor()!.A == 0, "Preserve transparent pixels in PNG copies.");
        using (var saved = new MagickImage(matte))
            Check(saved.ToByteArray(MagickFormat.Rgb).All(channel => channel > 250), "Use white behind transparent pixels in JPEG copies.");

        foreach (var format in PhotoFormat.Writable)
        {
            var path = Path.Combine(work, "Format" + format.Extensions[0]);
            upright.SaveCopy(Scanned(camera), path);
            var decoded = PhotoEdits.LoadPreview(Scanned(path));
            Check(decoded.Original == format, $"A {format.Name} export should reopen in its original format.");
        }
        Check(PhotoFormat.Original("Camera.dng", MagickFormat.Tiff) is null &&
              PhotoFormat.Original("Camera.nef", MagickFormat.Jpeg) is null,
            "A preview embedded in a RAW file is not an output format.");
        Reject<ArgumentException>(() => upright.SaveCopy(Scanned(camera), Path.Combine(work, "Invalid.dng")));

        var animated = Path.Combine(work, "Animated.gif");
        using (var frames = new MagickImageCollection
        {
            new MagickImage(MagickColors.Red, 32, 16),
            new MagickImage(MagickColors.Blue, 32, 16)
        })
            File.WriteAllBytes(animated, frames.ToByteArray(MagickFormat.Gif));
        Reject<NotSupportedException>(() => upright.SaveCopy(Scanned(animated), Path.Combine(work, "flattened.png")));
        SaveOriginal(work, source, animated);
    }

    private static void SaveOriginal(string work, string source, string animated)
    {
        const string captured = "2024:03:17 09:08:07";
        var png = Scanned(source);
        var camera = Path.Combine(work, "RotatedCamera.jpg");
        using (var photo = new MagickImage(source))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.DateTimeOriginal, captured);
            photo.SetProfile(exif);
            photo.Orientation = Orientation.RightTop;
            photo.Write(camera, MagickFormat.Jpeg);
        }

        var mismatch = Path.Combine(work, "Disguised.jpg");
        File.Copy(source, mismatch);
        var unsupported = Path.Combine(work, "Unsupported.png");
        File.WriteAllText(unsupported, "P3\n2 1\n255\n255 0 0 0 0 255\n");
        var paths = Directory.GetFiles(work).ToHashSet();
        var rotate = new PhotoEdits(QuarterTurns: 1);
        var original = File.ReadAllBytes(source);
        var animation = File.ReadAllBytes(animated);
        var ppm = File.ReadAllBytes(unsupported);
        Reject<InvalidOperationException>(() => new PhotoEdits().SaveOriginal(png));
        Reject<NotSupportedException>(() => rotate.SaveOriginal(Scanned(mismatch)));
        Reject<NotSupportedException>(() => rotate.SaveOriginal(Scanned(unsupported)));
        Reject<NotSupportedException>(() => rotate.SaveOriginal(Scanned(animated)));
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddDays(-1));
        Reject<IOException>(() => rotate.SaveOriginal(png));
        Check(File.ReadAllBytes(source).SequenceEqual(original) && File.ReadAllBytes(mismatch).SequenceEqual(original) &&
              File.ReadAllBytes(unsupported).SequenceEqual(ppm) && File.ReadAllBytes(animated).SequenceEqual(animation),
            "Rejected edits must leave every original untouched.");

        var updated = rotate.SaveOriginal(Scanned(source));
        var current = Scanned(source);
        using (var saved = new MagickImage(source))
        using (var pixels = saved.GetPixels())
            Check(updated.Size == current.Size && updated.MTimeTicks == current.MTimeTicks &&
                  updated.Width == 1000 && updated.Height == 2000 && saved.Width == 1000 && saved.Height == 2000 &&
                  pixels.GetPixel(500, 500).ToColor()!.R > 245 && pixels.GetPixel(500, 1500).ToColor()!.B > 245,
                "Rotate the full-resolution PNG clockwise in place and return its new file version.");

        // EXIF 6 turns the original clockwise once. The edit turns it clockwise again.
        updated = rotate.SaveOriginal(Scanned(camera));
        current = Scanned(camera);
        using (var saved = new MagickImage(camera))
        {
            Check(saved.Width == 2000 && saved.Height == 1000 &&
                  saved.GetExifProfile()?.GetValue(ExifTag.DateTimeOriginal)?.Value == captured,
                "Bake the rotation into the full-size JPEG pixels and keep the capture timestamp.");
            saved.AutoOrient();
            using var pixels = saved.GetPixels();
            Check(updated.Size == current.Size && updated.MTimeTicks == current.MTimeTicks &&
                  updated.Width == 2000 && updated.Height == 1000 && saved.Width == 2000 && saved.Height == 1000 &&
                  pixels.GetPixel(500, 500).ToColor()!.B > 240 && pixels.GetPixel(1500, 500).ToColor()!.R > 240,
                "Apply the existing EXIF orientation and the edit exactly once when reopening the JPEG.");
        }
        Check(paths.SetEquals(Directory.GetFiles(work)), "Saving originals must leave no copies or temporary files.");
    }

    private static FileDto Scanned(string path)
    {
        var file = new FileInfo(path);
        return new(0, path, file.Name, file.DirectoryName!, null, "image", file.Length, 0, 0, "", 0, null,
            0, [], null, false, file.LastWriteTimeUtc.Ticks, null);
    }

    private static byte[] Center(BitmapSource image)
    {
        var bgra = new byte[4];
        image.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), bgra, 4, 0);
        return bgra;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
