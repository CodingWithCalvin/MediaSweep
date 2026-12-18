using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MediaSweep.Desktop;

internal sealed record ResultFilter(string Label, int Count, string Hint);

public partial class MainWindow
{
    private void SetReview(Review? review)
    {
        ClosePreview();
        _updating = true;
        _review = review;
        ResultFiles = [];
        _galleryGroups.Clear();
        GridResults.ItemsSource = null;
        Filter.SelectedIndex = -1;
        Filter.ItemsSource = null;
        Search.Clear();
        Threshold.Value = 50;
        _updating = false;
        if (review is null) return;
        var data = review.Data;
        var warnings = new List<string>();
        if (data.Errors.Count > 0) warnings.Add($"Unreadable files · {data.Errors.Count:N0}. Choose Unreadable for details.");
        if (_run?.Warning is { } warning) warnings.Add(warning);
        if (data.Stats.Videos > 0 && !data.Stats.VideosAnalyzed) warnings.Add("Install ffmpeg for video previews and similarity checks.");
        if (data.Stats.SkippedCloudOnly > 0) warnings.Add($"Skipped {data.Stats.SkippedCloudOnly:N0} cloud-only files.");
        ResultWarning.Text = string.Join("  ", warnings);
        ResultWarning.Visibility = Visible(warnings.Count > 0);
        RefreshFilters(review);
        RefreshRows();
        Destination.Text = review.Moves.FirstOrDefault()?.Destination ??
            (_preferences.Destination.Length > 0 ? _preferences.Destination :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MediaSweep-Quarantine"));
    }

    private void RefreshFilters(Review review)
    {
        var data = review.Data;
        int minScore = (int)Threshold.Value;
        int copies = data.Exact.Sum(g => g.Items.Count - 1);
        int rotations = review.Rotations.Count();
        var selected = Filter.SelectedIndex;
        ResultFilter[] filters =
        [
            new("Files with issues", review.IssueCount(minScore), "One tile per file with an unresolved finding. Related copies appear together."),
            new("Exact duplicates", data.Exact.Count, $"{copies:N0} extra copies · {ScanCommand.FormatBytes(data.Stats.Wasted)} reclaimable"),
            new("Similar photos", data.Similar.Count, "Compare groups of visually similar photos."),
            new("Similar videos", data.Videos.Count, "Compare groups of visually similar videos."),
            new("Likely junk", review.JunkFiles(minScore).Count(), $"Files with a junk score of {minScore} or higher."),
            new("AI flags", review.ModelFlags.Count(), "Photos flagged by the local model."),
            new("Not junk", review.WithState(ReviewState.NotJunk).Count(), "Review or undo dismissed findings."),
            new("Processed", review.WithState(ReviewState.Processed).Count(), "Reopen finished photos or view saved edits."),
            new("Unreadable", data.Errors.Count, "Files that could not be read."),
            new("All files", data.Files.Count, $"{data.Stats.Photos:N0} photos · {data.Stats.Videos:N0} videos · {ScanCommand.FormatBytes(data.Stats.Bytes)}"),
            new("Needs rotation", rotations, _run?.CheckRotation == true || rotations > 0
                ? "Review photos that may be sideways or upside down." : "Choose Scan again and enable Check photo rotation.")
        ];
        _updating = true;
        Filter.ItemsSource = filters;
        Filter.SelectedIndex = selected >= 0 ? selected : (int)Category.Issues;
        _updating = false;
    }

    private static string FileCount(int count) => count == 1 ? "1 file" : $"{count:N0} files";

    private void ClearSearch(object sender, RoutedEventArgs e) => Search.Clear();

    private void FilterResults(object sender, RoutedEventArgs e)
    {
        if (_updating || _review is null || Filter.SelectedIndex < 0) return;
        if (sender == Threshold) RefreshFilters(_review);
        RefreshRows();
    }

    private void RefreshRows(int reviewIndex = -1)
    {
        if (_review is null) return;
        var category = (Category)Filter.SelectedIndex;
        JunkFilter.Visibility = Visible(category is Category.Junk or Category.Issues);
        var search = Search.Text.Trim();
        var rows = _review.Rows(category, search, (int)Threshold.Value);
        ResultFiles = rows;
        ShownCount.Text = $"{rows.Count:N0} shown";
        NoMatches.Visibility = Visible(rows.Count == 0);
        if (rows.Count == 0)
        {
            NoMatches.Text = category switch
            {
                _ when search.Length > 0 => "No files match your search in this category.",
                Category.Issues => "No pending issues. Choose All files to browse this scan.",
                Category.Rotation when _run?.CheckRotation != true =>
                    "This scan did not use the built-in rotation check. Choose Scan again and enable Check photo rotation.",
                Category.Rotation => "No pending rotation suggestions. To check a photo yourself, choose All files and then Edit photo.",
                Category.NotJunk => "No files marked as not junk.",
                Category.Processed => "No photos marked as processed.",
                Category.All => "This scan found no media files.",
                _ => "No active findings in this category."
            };
        }
        LayoutGallery();
        if (reviewIndex >= 0 && rows.Count > 0)
        {
            var next = Math.Min(reviewIndex, rows.Count - 1);
            if (_previewIndex >= 0) ShowPreviewAt(next);
            else ScrollToTile(rows[next]);
        }
        else
        {
            ClosePreview();
            if (GridResults.HasItems) GridResults.ScrollIntoView(GridResults.Items[0]);
        }
        PickShown.Visibility = Visible(category is Category.Issues or Category.Exact or Category.Photos or Category.Videos or Category.Junk or Category.Model);
        PickShown.Content = category is Category.Junk or Category.Model ? "Select shown" : "Select suggested";
        PickShown.IsEnabled = rows.Any(r => r.CanSelect && (r.Suggested || category is Category.Junk or Category.Model));
        UpdateCount();
    }

    private void ToggleNotJunk(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: ResultRow { CanCorrect: true } row }) return;
        SaveDecision(row, row.NotJunk ? ReviewState.Pending : ReviewState.NotJunk);
    }

    private void ToggleProcessed(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: ResultRow { CanProcess: true } row }) return;
        SaveDecision(row, row.Processed ? ReviewState.Pending : ReviewState.Processed);
    }

    private void EditPhoto(object sender, RoutedEventArgs e)
    {
        if (_busy || _review is null || _run is null || DetailPanel.DataContext is not ResultRow { CanEdit: true } row) return;
        var editor = new PhotoEditor(row.File) { Owner = this };
        if (row.NotJunk)
        {
            // Saving a copy must not replace a dismissal with a different, reversible decision.
            editor.ProcessOriginal.IsChecked = false;
            editor.ProcessOriginal.Visibility = Visibility.Collapsed;
        }
        if (editor.ShowDialog() != true) return;
        var state = editor.MarkProcessed ? ReviewState.Processed : row.Decision.State;
        if (editor.Replacement is not { } replacement)
        {
            SaveDecision(row, state, editor.SavedPath);
            return;
        }

        int index = _previewIndex;
        try
        {
            _store.SaveReplacement(_run, _review, row.File.Id, replacement, state);
            StatusText.Text = $"Saved over {row.File.Name}." +
                (state == ReviewState.Processed ? " Marked as processed." : "");
        }
        catch (Exception ex)
        {
            Alert($"Saved over {row.File.Name}, but the scan history could not be updated. Scan again before moving files.\n\n{ex.Message}");
        }
        RefreshFilters(_review);
        RefreshRows(index);
    }

    private void SaveDecision(ResultRow row, ReviewState state, string? editedPath = null)
    {
        if (_review is null || _run is null) return;
        int index = ResultFiles.IndexOf(row);
        if (index < 0) return;
        try { _store.SaveDecision(_run, _review, row.File.Id, state, editedPath); }
        catch (Exception ex)
        {
            var copy = editedPath is null ? "" : $"The edited copy was saved to {editedPath}.\n\n";
            Alert(copy + "Could not save the review decision.\n\n" + ex.Message);
            return;
        }
        RefreshFilters(_review);
        RefreshRows(index);
        var saved = editedPath is null ? "" : $"Saved {editedPath}.  ";
        StatusText.Text = saved + (state switch
        {
            ReviewState.Processed => $"Marked {row.File.Name} as processed. Choose Processed to reopen it.",
            ReviewState.NotJunk => $"Marked {row.File.Name} as not junk. Choose Not junk to undo.",
            _ when editedPath is null => $"Restored the original findings for {row.File.Name}.",
            _ => "The original is still pending review."
        });
    }

    private void OpenEdit(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not ResultRow { EditedPath: { } path }) return;
        if (!File.Exists(path)) { Alert("The edited copy is no longer at " + path); return; }
        Launch(path);
    }

    private void ToggleFile(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ResultRow { CanSelect: true } row } box) return;
        bool selected = box.IsChecked == true;
        if (!ChangeSelection(ids =>
        {
            if (selected) ids.Add(row.File.Id);
            else ids.Remove(row.File.Id);
        }, row))
            box.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
    }

    private void SelectShown(object sender, RoutedEventArgs e)
    {
        if ((Category)Filter.SelectedIndex == Category.Rotation) return;
        bool all = (Category)Filter.SelectedIndex is Category.Junk or Category.Model;
        ChangeSelection(ids =>
        {
            foreach (var row in ResultFiles)
                if (row.CanSelect && (all || row.Suggested)) ids.Add(row.File.Id);
        });
    }

    private void ClearSelection(object sender, RoutedEventArgs e) => ChangeSelection(ids => ids.Clear());

    private bool ChangeSelection(Action<HashSet<int>> change, ResultRow? changedRow = null)
    {
        if (_busy || _run is not { } run || _review is not { } review) return false;
        // Keep the previous picks in the gallery and move plan until SQLite commits the change.
        var next = new HashSet<int>(review.Selection);
        change(next);
        if (!TrySaveSelection(run, next)) return false;
        review.Selection.Clear();
        review.Selection.UnionWith(next);
        if (changedRow is null) SyncPicks();
        else
        {
            changedRow.Selected = next.Contains(changedRow.File.Id);
            UpdateGroupWarning(changedRow);
        }
        UpdateCount();
        return true;
    }

    private bool TrySaveSelection(Run run, HashSet<int> selection)
    {
        try { _store.SaveSelection(run, selection); return true; }
        catch (Exception ex) { Alert("Could not save this selection.\n\n" + ex.Message); return false; }
    }

    private void UpdateCount()
    {
        var files = _review!.SelectedFiles();
        SelectionCount.Text = $"{files.Count:N0} selected   ·   {ScanCommand.FormatBytes(files.Sum(f => f.Size))}";
    }

    private void OpenMedia(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not ResultRow row) return;
        if (!File.Exists(row.CurrentPath)) { Alert("This file is no longer available."); return; }
        Launch(row.CurrentPath);
    }

    private void RevealMedia(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not ResultRow row) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.CurrentPath}\"")); }
        catch (Exception ex) { Alert(ex.Message); }
    }
}
