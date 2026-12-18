using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaSweep.Desktop;

// Keep each comparison together, including when its thumbnails wrap onto multiple lines.
internal sealed class GalleryGroup(string label, ResultRow[] files) : INotifyPropertyChanged
{
    public ResultRow[] Files { get; } = files;
    public string Heading => $"{label}   ·   {Files.Length:N0} files";
    public bool CanKeepBest => Files.Any(f => f.IsKeeper && f.CanSelect) && Files.Any(f => !f.IsKeeper && f.CanSelect);
    public string Warning => Files.All(f => f.Selected) ? "Every copy is selected" : "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void UpdateWarning() => PropertyChanged?.Invoke(this, new(nameof(Warning)));
}

internal sealed record GalleryBand(int Columns, ResultRow[] Files, GalleryGroup? Group);

public partial class MainWindow
{
    private readonly Dictionary<string, GalleryGroup> _galleryGroups = [];
    private int _galleryColumns, _previewIndex = -1;
    internal List<ResultRow> ResultFiles { get; private set; } = [];

    private const double MinimumTileWidth = 264;
    private int GalleryColumns => Math.Max(1, (int)((GridResults.ActualWidth - SystemParameters.VerticalScrollBarWidth) / MinimumTileWidth));

    private void ResizeGallery(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && GalleryColumns != _galleryColumns && ResultFiles.Count > 0) LayoutGallery();
    }

    private void LayoutGallery()
    {
        // WPF can recycle vertical rows. A single WrapPanel would load the entire photo library.
        _galleryColumns = GalleryColumns;
        _galleryGroups.Clear();
        var bands = new List<GalleryBand>();
        foreach (var set in ResultFiles.GroupBy(row => row.GroupLabel))
        {
            GalleryGroup? header = null;
            if (set.Key is { } label)
            {
                header = new GalleryGroup(label, set.ToArray());
                _galleryGroups.Add(label, header);
            }
            foreach (var files in set.Chunk(_galleryColumns))
            {
                bands.Add(new(_galleryColumns, files, header));
                header = null;
            }
        }
        GridResults.ItemsSource = bands;
    }

    private void KeepBest(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GalleryGroup { CanKeepBest: true } group }) PickGroup(group, true);
    }

    private void KeepGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GalleryGroup group }) PickGroup(group, false);
    }

    private void PickGroup(GalleryGroup group, bool keepBestOnly)
    {
        ChangeSelection(ids =>
        {
            foreach (var row in group.Files)
            {
                if (keepBestOnly && !row.IsKeeper && row.CanSelect) ids.Add(row.File.Id);
                else ids.Remove(row.File.Id);
            }
        });
    }

    private void UpdateGroupWarning(ResultRow row)
    {
        if (row.GroupLabel is { } label) _galleryGroups[label].UpdateWarning();
    }

    private void SyncPicks()
    {
        if (_review is null) return;
        foreach (var row in ResultFiles) row.Selected = _review.Selection.Contains(row.File.Id);
        foreach (var group in _galleryGroups.Values) group.UpdateWarning();
    }

    private void ViewFile(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ResultRow row }) OpenPreview(row);
    }

    internal void OpenPreview(ResultRow row)
    {
        if (_busy || _review is null) return;
        ShowPreviewAt(ResultFiles.IndexOf(row));
    }

    private void ShowPreviewAt(int index)
    {
        if (index < 0 || index >= ResultFiles.Count) return;
        var row = ResultFiles[index];
        _previewIndex = index;
        DetailPanel.DataContext = row;
        PreviewPosition.Text = $"{index + 1:N0} of {ResultFiles.Count:N0}";
        PreviousFileButton.IsEnabled = index > 0;
        NextFileButton.IsEnabled = index < ResultFiles.Count - 1;
        DetailScroll.ScrollToTop();
        FlagPanel.Visibility = Visible(row.FlagReason is not null);
        EditButton.Visibility = Visible(row.CanEdit);
        EditButton.Content = row.NeedsRotation ? "Rotate photo…" : "Edit photo";
        OpenEditButton.Visibility = Visible(row.EditedPath is not null);
        PreviewPick.Visibility = Visible(row.CanSelect);
        DetailPanel.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        if (!DetailPanel.IsKeyboardFocusWithin) BackToResults.Focus();
    }

    private void PreviousFile(object sender, RoutedEventArgs e) => ShowPreviewAt(_previewIndex - 1);
    private void NextFile(object sender, RoutedEventArgs e) => ShowPreviewAt(_previewIndex + 1);
    private void LeavePreview(object sender, RoutedEventArgs e) => ClosePreview();

    private void PreviewKeys(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: ClosePreview(); break;
            case Key.Left: ShowPreviewAt(_previewIndex - 1); break;
            case Key.Right: ShowPreviewAt(_previewIndex + 1); break;
            default: return;
        }
        e.Handled = true;
    }

    internal void ClosePreview()
    {
        if (_previewIndex < 0) return;
        var row = DetailPanel.DataContext as ResultRow;
        _previewIndex = -1;
        DetailPanel.DataContext = null;
        DetailPanel.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (row is not null) ScrollToTile(row);
        GridResults.Focus();
    }

    private void ScrollToTile(ResultRow row)
    {
        if (GridResults.Items.OfType<GalleryBand>().FirstOrDefault(b => b.Files.Contains(row)) is { } band)
            GridResults.ScrollIntoView(band);
    }
}
