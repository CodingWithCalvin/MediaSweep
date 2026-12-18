using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MediaSweep.Desktop;

public partial class MainWindow
{
    private void SetReview(Review? review)
    {
        _updating = true;
        _review = review;
        GridResults.ItemsSource = null;
        Filter.Items.Clear();
        Search.Clear();
        Threshold.Value = 50;
        _updating = false;
        if (review is null) return;
        var data = review.Data;
        int count = data.Files.Count;
        int copies = data.Exact.Sum(g => g.Items.Count - 1);
        TotalStat.Text = FileCount(count);
        TotalStat.ToolTip = $"{data.Stats.Photos:N0} photos · {data.Stats.Videos:N0} videos · {ScanCommand.FormatBytes(data.Stats.Bytes)}";
        ExactStat.Text = $"{copies:N0} {(copies == 1 ? "copy" : "copies")} · {ScanCommand.FormatBytes(data.Stats.Wasted)}";
        int similar = data.Similar.Count + data.Videos.Count;
        SimilarStat.Text = $"{similar:N0} similar {(similar == 1 ? "set" : "sets")}";
        var warnings = new List<string>();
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
        int junk = review.JunkFiles((int)Threshold.Value).Count();
        int flags = review.ModelFlags.Count();
        int rotations = review.Rotations.Count();
        JunkStat.Text = $"{junk:N0} likely junk";
        var rotationChecked = _run?.CheckRotation == true || rotations > 0;
        RotationStat.Content = rotationChecked ? $"{rotations:N0} to rotate  →" : "Rotation off  →";
        RotationStat.ToolTip = rotationChecked ? "Review photos that may be sideways or upside down." :
            "Choose Scan again and enable Check photo rotation.";
        FlagStat.Visibility = Visible(_run?.Vision == true || flags > 0);
        FlagStat.Content = $"{flags:N0} AI {(flags == 1 ? "flag" : "flags")}  →";
        string[] labels = ["Exact duplicates", "Similar photos", "Similar videos", "Likely junk", "AI flags",
            "Not junk", "Processed", "Unreadable", "All files", "Needs rotation"];
        int[] counts = [data.Exact.Count, data.Similar.Count, data.Videos.Count, junk, flags,
            review.WithState(ReviewState.NotJunk).Count(), review.WithState(ReviewState.Processed).Count(),
            data.Errors.Count, data.Files.Count, rotations];
        int selected = Filter.SelectedIndex;
        if (selected < 0) selected = (int)review.DefaultCategory(_run?.CheckRotation == true, (int)Threshold.Value);
        _updating = true;
        Filter.Items.Clear();
        for (int i = 0; i < labels.Length; i++) Filter.Items.Add($"{labels[i]}  ({counts[i]:N0})");
        Filter.SelectedIndex = selected;
        _updating = false;
    }

    private static string FileCount(int count) => count == 1 ? "1 file" : $"{count:N0} files";

    private void ClearSearch(object sender, RoutedEventArgs e) => Search.Clear();

    private void ShowFlags(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Filter.SelectedIndex = (int)(sender == RotationStat ? Category.Rotation : Category.Model);
    }

    private void FilterResults(object sender, RoutedEventArgs e)
    {
        if (_updating || _review is null || Filter.SelectedIndex < 0) return;
        if (sender == Threshold) RefreshFilters(_review);
        RefreshRows();
    }

    private void RefreshRows(int index = 0)
    {
        if (_review is null) return;
        var category = (Category)Filter.SelectedIndex;
        JunkFilter.Visibility = Visible(category == Category.Junk);
        Filter.ToolTip = category == Category.Rotation && _run?.CheckRotation != true
            ? "This scan did not use the built-in rotation check." : null;
        var search = Search.Text.Trim();
        var rows = _review.Rows(category, search, (int)Threshold.Value);
        GridResults.ItemsSource = rows;
        NoMatches.Visibility = Visible(rows.Count == 0);
        if (rows.Count == 0)
        {
            NoMatches.Text = category switch
            {
                _ when search.Length > 0 => "No files match your search in this category.",
                Category.Rotation when _run?.CheckRotation != true =>
                    "This scan did not use the built-in rotation check. Choose Scan again and enable Check photo rotation.",
                Category.Rotation => "No pending rotation suggestions. To check a photo yourself, choose All files and then Edit photo.",
                Category.NotJunk => "No files marked as not junk.",
                Category.Processed => "No photos marked as processed.",
                Category.All => "This scan found no media files.",
                _ => "No active findings in this category."
            };
        }
        if (rows.Count > 0)
        {
            GridResults.SelectedIndex = Math.Clamp(index, 0, rows.Count - 1);
            GridResults.ScrollIntoView(GridResults.SelectedItem);
        }
        DetailPanel.Visibility = Visible(rows.Count > 0);
        EditButton.Content = category == Category.Rotation ? "Rotate photo…" : "Edit photo";
        PickShown.Visibility = Visible(category is Category.Exact or Category.Photos or Category.Videos or Category.Junk or Category.Model);
        PickShown.Content = category is Category.Junk or Category.Model ? "Select shown" : "Select suggested";
        PickShown.IsEnabled = rows.Any(r => r.CanSelect && (r.Suggested || category is Category.Junk or Category.Model));
        UpdateCount();
    }

    private void ShowDetail(object sender, SelectionChangedEventArgs e)
    {
        var row = GridResults.SelectedItem as ResultRow;
        DetailPanel.DataContext = row;
        DetailScroll.ScrollToTop();
        FlagPanel.Visibility = Visible(row?.FlagReason is not null);
        EditButton.Visibility = Visible(row?.CanEdit == true);
        OpenEditButton.Visibility = Visible(row?.EditedPath is not null);
        ProcessButton.Visibility = Visible(row?.CanProcess == true);
        ProcessButton.Content = row?.Processed == true ? "Reopen photo" : "Mark processed";
        ProcessButton.ToolTip = row?.Processed == true
            ? "Return this photo to review. Any edited copy stays on disk."
            : "Finish reviewing this original and remove it from flags and pending moves across scans.";
        NotJunkButton.Visibility = Visible(row?.CanCorrect == true);
        NotJunkButton.Content = row?.NotJunk == true ? "Undo not junk" : "Not junk";
        NotJunkButton.ToolTip = row?.NotJunk == true
            ? "Restore the original findings for this file."
            : "Dismiss junk and AI flags and exclude this file from moves until you undo. Applies across scans while the file is unchanged.";
    }

    private void ToggleNotJunk(object sender, RoutedEventArgs e)
    {
        if (_busy || _review is null || _run is null || GridResults.SelectedItem is not ResultRow { CanCorrect: true } row) return;
        SaveDecision(row, row.NotJunk ? ReviewState.Pending : ReviewState.NotJunk);
    }

    private void ToggleProcessed(object sender, RoutedEventArgs e)
    {
        if (_busy || GridResults.SelectedItem is not ResultRow { CanProcess: true } row) return;
        SaveDecision(row, row.Processed ? ReviewState.Pending : ReviewState.Processed);
    }

    private void EditPhoto(object sender, RoutedEventArgs e)
    {
        if (_busy || _review is null || _run is null || GridResults.SelectedItem is not ResultRow { CanEdit: true } row) return;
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

        int index = GridResults.SelectedIndex;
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
        int index = GridResults.SelectedIndex;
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
        if (GridResults.SelectedItem is not ResultRow { EditedPath: { } path }) return;
        if (!File.Exists(path)) { Alert("The edited copy is no longer at " + path); return; }
        Launch(path);
    }

    private void ToggleFile(object sender, RoutedEventArgs e)
    {
        if (_review is null || sender is not CheckBox { DataContext: ResultRow row } box || !row.CanSelect) return;
        row.Selected = box.IsChecked == true;
        if (row.Selected) _review.Selection.Add(row.File.Id);
        else _review.Selection.Remove(row.File.Id);
        GridResults.SelectedItem = row;
        SaveSelection();
    }

    private void SelectShown(object sender, RoutedEventArgs e)
    {
        if (_review is null || (Category)Filter.SelectedIndex == Category.Rotation) return;
        bool all = (Category)Filter.SelectedIndex is Category.Junk or Category.Model;
        foreach (ResultRow row in GridResults.Items)
            if (row.CanSelect && (all || row.Suggested)) _review.Selection.Add(row.File.Id);
        SaveSelection();
        FilterResults(sender, e);
    }

    private void ClearSelection(object sender, RoutedEventArgs e)
    {
        if (_review is null) return;
        _review.Selection.Clear();
        SaveSelection();
        FilterResults(sender, e);
    }

    private void SaveSelection()
    {
        try { _store.SaveSelection(_run!, _review!.Selection); }
        catch (Exception ex) { Alert("Could not save this selection.\n\n" + ex.Message); }
        UpdateCount();
    }

    private void UpdateCount()
    {
        var files = _review!.SelectedFiles();
        SelectionCount.Text = $"{files.Count:N0} selected   ·   {ScanCommand.FormatBytes(files.Sum(f => f.Size))}";
    }

    private void OpenMedia(object sender, RoutedEventArgs e)
    {
        if (GridResults.SelectedItem is not ResultRow row) return;
        if (!File.Exists(row.CurrentPath)) { Alert("This file is no longer available."); return; }
        Launch(row.CurrentPath);
    }

    private void RevealMedia(object sender, RoutedEventArgs e)
    {
        if (GridResults.SelectedItem is not ResultRow row) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.CurrentPath}\"")); }
        catch (Exception ex) { Alert(ex.Message); }
    }
}
