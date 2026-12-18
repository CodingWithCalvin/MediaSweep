using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaSweep.Desktop;

/// <summary>Decodes only visible previews. Recycled rows release their bitmap and cancel pending work.</summary>
public sealed class MediaPreview : Image
{
    public static readonly DependencyProperty FilePathProperty = DependencyProperty.Register(
        nameof(FilePath), typeof(string), typeof(MediaPreview), new PropertyMetadata(null, InputChanged));
    // Editing in place changes the preview without changing its path.
    public static readonly DependencyProperty ModifiedProperty = DependencyProperty.Register(
        nameof(Modified), typeof(long), typeof(MediaPreview), new PropertyMetadata(0L, InputChanged));
    public static readonly DependencyProperty DurationProperty = DependencyProperty.Register(
        nameof(Duration), typeof(double), typeof(MediaPreview), new PropertyMetadata(0d, InputChanged));
    public static readonly DependencyProperty MaxSideProperty = DependencyProperty.Register(
        nameof(MaxSide), typeof(int), typeof(MediaPreview), new PropertyMetadata(160, InputChanged));
    private static readonly DependencyPropertyKey UnavailablePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(Unavailable), typeof(bool), typeof(MediaPreview), new PropertyMetadata(false));
    public static readonly DependencyProperty UnavailableProperty = UnavailablePropertyKey.DependencyProperty;

    public string? FilePath { get => (string?)GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }
    public long Modified { get => (long)GetValue(ModifiedProperty); set => SetValue(ModifiedProperty, value); }
    public double Duration { get => (double)GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    public int MaxSide { get => (int)GetValue(MaxSideProperty); set => SetValue(MaxSideProperty, value); }
    public bool Unavailable => (bool)GetValue(UnavailableProperty);

    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);
    private CancellationTokenSource? _pending;

    public MediaPreview()
    {
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Reset();
    }

    private static void InputChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
        => ((MediaPreview)obj).Refresh();

    private void Reset()
    {
        _pending?.Cancel();
        _pending = null;
        Source = null;
        SetValue(UnavailablePropertyKey, false);
    }

    private async void Refresh()
    {
        Reset();
        var path = FilePath;
        if (!IsLoaded) return;
        if (string.IsNullOrWhiteSpace(path))
        {
            SetValue(UnavailablePropertyKey, true);
            return;
        }

        using var request = new CancellationTokenSource();
        _pending = request;
        var ct = request.Token;
        var size = Math.Clamp(MaxSide, 1, 4096);
        var duration = Duration;
        try
        {
            // Skip transient rows during rapid scrolling and coalesce binding changes.
            await Task.Delay(60, ct);
            await DecodeSlots.WaitAsync(ct);
            BitmapSource? bitmap;
            try
            {
                bitmap = await Task.Run(() => DecodeAsync(path, duration, size, ct), ct);
            }
            finally
            {
                DecodeSlots.Release();
            }

            // ImageMagick can finish a synchronous read after the row has been reused.
            if (ct.IsCancellationRequested) return;
            Source = bitmap;
            SetValue(UnavailablePropertyKey, bitmap is null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            // A missing file, broken image or failed decoder only affects this preview.
            if (!ct.IsCancellationRequested) SetValue(UnavailablePropertyKey, true);
        }
        finally
        {
            if (_pending == request) _pending = null;
        }
    }

    private static async Task<BitmapSource?> DecodeAsync(string path, double duration, int size, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.Offline)) return null;

        BitmapSource bitmap;
        if (FileScanner.VideoExtensions.Contains(file.Extension))
        {
            var video = VideoAnalyzer.TryCreate(null);
            if (video is null) return null;
            var time = double.IsFinite(duration) && duration > 0 ? duration * 0.42 : 0;
            if (await video.ExtractFrameAsync(path, time, size, ct) is not { } frame) return null;
            bitmap = BitmapSource.Create(frame.W, frame.H, 96, 96, PixelFormats.Rgb24, null, frame.Rgb, frame.W * 3);
        }
        else
        {
            var jpeg = ImageAnalyzer.Preview(path, size);
            ct.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(jpeg, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            bitmap = image;
        }

        bitmap.Freeze();
        return bitmap;
    }
}
