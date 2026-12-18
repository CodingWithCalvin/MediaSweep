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
