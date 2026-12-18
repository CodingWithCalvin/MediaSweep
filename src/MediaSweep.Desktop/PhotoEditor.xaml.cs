using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaSweep.Desktop;

public partial class PhotoEditor : Window
{
    private static readonly PhotoEdits Defaults = new();
    private readonly ReportWriter.FileDto _file;
    private readonly SemaphoreSlim _renderSlot = new(1);
    private PhotoEdits _edits = Defaults;
    private PhotoSource? _source;
    private BitmapSource? _original, _edited;
    private int _shownTurns;
    private CancellationTokenSource? _pending;
    private bool _comparing, _resetting, _saving;
    private Point? _anchor;
    private Rect? _previousCrop;

    internal string SavedPath { get; private set; } = "";
    internal PhotoVersion? Replacement { get; private set; }
    internal bool MarkProcessed { get; private set; }

    internal PhotoEditor(ReportWriter.FileDto file)
    {
        _file = file;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        FileName.Text = file.Name;
        FileName.ToolTip = file.Path;
        FileInfoText.Text = $"{file.W:N0} × {file.H:N0} px   ·   {ScanCommand.FormatBytes(file.Size)}";
        if (file.Review is { Flagged: true } review && !string.IsNullOrWhiteSpace(review.Reason))
        {
            ReviewReason.Text = review.Reason;
            ReviewHint.Visibility = Visibility.Visible;
        }
    }

    private async void LoadPhoto(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync(bool debounce = false)
    {
        _pending?.Cancel();
        using var request = _pending = new CancellationTokenSource();
        var ct = request.Token;
        // Crop stays interactive on the whole image and is applied only when saving.
        var settings = _edits with { Crop = null };
        UpdateControls();
        try
        {
            if (_source is null)
            {
                _source = await Task.Run(() => PhotoEdits.LoadPreview(_file), ct);
                OutputFormat.ItemsSource = PhotoFormat.Writable;
                OutputFormat.SelectedItem = _source.Original;
                FormatHint.Text = _source.Original is { } original ? $"Original format · {original.Name}"
                    : $"{Path.GetExtension(_file.Name).TrimStart('.').ToUpperInvariant()} export is unavailable. Choose a format for this copy.";
                _original = await Task.Run(() => Defaults.Preview(_source), ct);
            }
            if (settings == Defaults)
            {
                _edited = _original;
                return;
            }
            if (debounce) await Task.Delay(120, ct);
            // Only one native render can run at a time. Ignore stale completions during rapid changes.
            await _renderSlot.WaitAsync(ct);
            try
            {
                var bitmap = await Task.Run(() => settings.Preview(_source), ct);
                if (!ct.IsCancellationRequested) _edited = bitmap;
            }
            finally { _renderSlot.Release(); }
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _edited = null;
            NoticeText.Text = ex.Message;
        }
        finally
        {
            if (_pending == request)
            {
                _shownTurns = settings.QuarterTurns;
                _pending = null;
                UpdateControls();
            }
        }
    }

    private void UpdateControls()
    {
        var busy = _pending is not null || _saving;
        Tools.IsEnabled = _original is not null && !_comparing && !_saving;
        OriginalButton.IsEnabled = EditedButton.IsEnabled = _original is not null && !_saving;
        ProcessOriginal.IsEnabled = _original is not null && !_saving;
        CancelButton.IsEnabled = !_saving;
        Preview.Source = _comparing ? _original : _edited;
        CropLayer.IsHitTestVisible = !busy && !_comparing && _edited is not null;
        OutputFormat.IsEnabled = _original is not null && !_saving;
        UpdateSaveControls();
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = Preview.Source is null || _saving ? Visibility.Visible : Visibility.Collapsed;
        DrawCrop();
    }

    private void UpdateSaveControls()
    {
        ResetButton.IsEnabled = Tools.IsEnabled && _edits != Defaults;
        SaveButton.IsEnabled = CropLayer.IsHitTestVisible && OutputFormat.SelectedItem is PhotoFormat;
        var restriction = ReplacementRestriction();
        SaveOriginalButton.IsEnabled = SaveButton.IsEnabled && restriction is null;
        SaveHint.Text = restriction ?? "Replacing the original cannot be undone.";
    }

    private string? ReplacementRestriction()
    {
        if (_saving) return NoticeText.Text;
        if (_pending is not null) return "Preparing preview…";
        if (_edited is null) return "Preview unavailable.";
        if (_comparing) return "Choose Edited to save changes.";
        if (_source?.Original is not { } format) return "This format can only be saved as a copy.";
        if (!format.Matches(_file.Path)) return "The file extension does not match the image format. Save a copy.";
        if (!Equals(OutputFormat.SelectedItem, format)) return $"Format changes require a copy. Choose {format.Name} to replace the original.";
        if (_edits == Defaults) return "Make an edit to enable saving over the original.";
        return null;
    }

    private void ChangeFormat(object sender, SelectionChangedEventArgs e)
    {
        if (_original is not null) UpdateControls();
    }

    private void Compare(object sender, RoutedEventArgs e)
    {
        _comparing = sender == OriginalButton;
        OriginalButton.SetResourceReference(StyleProperty, _comparing ? "WorkspaceTabActive" : "WorkspaceTab");
        EditedButton.SetResourceReference(StyleProperty, _comparing ? "WorkspaceTab" : "WorkspaceTabActive");
        UpdateControls();
    }

    private async void Adjust(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_resetting || _original is null) return;
        _edits = _edits with { Brightness = Brightness.Value, Contrast = Contrast.Value, Saturation = Saturation.Value };
        await RefreshAsync(debounce: true);
    }

    private async void Rotate(object sender, RoutedEventArgs e)
    {
        bool right = sender == RotateRightButton;
        // Carry the same selected pixels around the rotation instead of discarding the crop.
        Rect? crop = null;
        if (_edits.Crop is { } r)
            crop = right ? new Rect(Math.Max(0, 1 - r.Bottom), r.Left, r.Height, r.Width)
                         : new Rect(r.Top, Math.Max(0, 1 - r.Right), r.Height, r.Width);
        _edits = _edits with { QuarterTurns = (_edits.QuarterTurns + (right ? 1 : 3)) % 4, Crop = crop };
        await RefreshAsync();
    }

    private async void ResetAll(object sender, RoutedEventArgs e)
    {
        _resetting = true;
        Brightness.Value = Contrast.Value = Saturation.Value = 0;
        _resetting = false;
        _edits = Defaults;
        await RefreshAsync();
    }

    private void ClearCrop(object sender, RoutedEventArgs e) => SetCrop(null);

    private void SetCrop(Rect? crop)
    {
        if (crop == new Rect(0, 0, 1, 1)) crop = null;
        _edits = _edits with { Crop = crop };
        UpdateSaveControls();
        DrawCrop();
    }

    private void CropLayerResized(object sender, SizeChangedEventArgs e) => DrawCrop();

    private void DrawCrop()
    {
        ClearCropButton.IsEnabled = _edits.Crop.HasValue;
        if (_file.W > 0 && _file.H > 0)
        {
            var (width, height) = _edits.Dimensions(_file.W, _file.H);
            Dimensions.Text = $"{width:N0} × {height:N0} px";
        }
        // Preserve the frame during slider updates, but don't project a rotated crop onto the previous image.
        if (_edits.Crop is not { } crop || _edited is null || _comparing || _shownTurns != _edits.QuarterTurns)
        {
            Shade.Data = null;
            CropBox.Visibility = Visibility.Collapsed;
            return;
        }
        var size = CropLayer.RenderSize;
        crop.Scale(size.Width, size.Height);
        Shade.Data = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(size)), new RectangleGeometry(crop));
        CropBox.Visibility = Visibility.Visible;
        Canvas.SetLeft(CropBox, crop.Left);
        Canvas.SetTop(CropBox, crop.Top);
        CropBox.Width = crop.Width;
        CropBox.Height = crop.Height;
    }

    private Point ImagePoint(MouseEventArgs e)
    {
        var point = e.GetPosition(CropLayer);
        return new Point(Math.Clamp(point.X / CropLayer.ActualWidth, 0, 1),
                         Math.Clamp(point.Y / CropLayer.ActualHeight, 0, 1));
    }

    private void BeginCrop(object sender, MouseButtonEventArgs e)
    {
        if (!CropLayer.CaptureMouse()) return;
        _anchor = ImagePoint(e);
        _previousCrop = _edits.Crop;
        e.Handled = true;
    }

    private void DragCrop(object sender, MouseEventArgs e)
    {
        if (CropLayer.ActualWidth <= 0 || CropLayer.ActualHeight <= 0) return;
        var position = ImagePoint(e);
        if (_anchor is not { } start)
        {
            CropLayer.Cursor = _edits.Crop?.Contains(position) == true ? Cursors.SizeAll : Cursors.Cross;
            return;
        }
        if (_previousCrop is { } old && old.Contains(start))
        {
            var offset = position - start;
            old.X = Math.Clamp(old.X + offset.X, 0, 1 - old.Width);
            old.Y = Math.Clamp(old.Y + offset.Y, 0, 1 - old.Height);
            SetCrop(old);
            return;
        }
        var rect = new Rect(start, position);
        if (rect.Width * CropLayer.ActualWidth >= 3 && rect.Height * CropLayer.ActualHeight >= 3)
            SetCrop(rect);
    }

    private void FinishCrop(object sender, MouseButtonEventArgs e)
    {
        if (_anchor is null) return;
        DragCrop(sender, e);
        CropLayer.ReleaseMouseCapture();
    }

    private void EndDrag(object sender, MouseEventArgs e) => _anchor = null;

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _anchor is null) return;
        SetCrop(_previousCrop);
        CropLayer.ReleaseMouseCapture();
        e.Handled = true;
    }

    private string? ChooseCopyPath(PhotoFormat format)
    {
        var extension = format.ExtensionFor(_file.Name);
        var dialog = new SaveFileDialog
        {
            Title = "Save edited copy",
            InitialDirectory = _file.Dir,
            FileName = Path.GetFileNameWithoutExtension(_file.Name) + " - edited" + extension,
            Filter = format.Filter,
            DefaultExt = extension,
            OverwritePrompt = false
        };
        dialog.FileOk += (_, args) =>
        {
            var valid = format.Matches(dialog.FileName);
            if (valid && !Path.Exists(dialog.FileName)) return;
            args.Cancel = true;
            MessageBox.Show(valid ? "That name is already in use. Choose a new filename."
                : $"Use the {extension} extension or choose a different output format in the editor.", "Save edited copy",
                MessageBoxButton.OK, MessageBoxImage.Information);
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async void SavePhoto(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true } || OutputFormat.SelectedItem is not PhotoFormat format) return;
        bool replace = sender == SaveOriginalButton;
        string copyPath = "";
        if (replace)
        {
            if (ReplacementRestriction() is not null) return;
            var confirm = MessageBox.Show(this,
                $"Replace the original photo?\n\n{_file.Path}\n\n" +
                "MediaSweep will re-encode this photo at 8 bits per channel. Image quality may change and metadata may be lost.\n\n" +
                "No backup will be created. You cannot undo this change.",
                "Save over original", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
        }
        else
        {
            if (ChooseCopyPath(format) is not { } path) return;
            copyPath = path;
        }

        _saving = true;
        NoticeText.Text = replace ? "Saving over original…" : "Saving edited copy…";
        UpdateControls();
        var settings = _edits;
        try
        {
            if (replace) Replacement = await Task.Run(() => settings.SaveOriginal(_file));
            else await Task.Run(() => settings.SaveCopy(_file, copyPath));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, replace ? "Could not replace the original" : "Could not save the edited copy",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            _saving = false;
            UpdateControls();
        }
        SavedPath = copyPath;
        MarkProcessed = ProcessOriginal.IsChecked == true;
        DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_saving) e.Cancel = true;
        if (!e.Cancel)
        {
            _pending?.Cancel();
            _pending = null;
        }
    }
}
