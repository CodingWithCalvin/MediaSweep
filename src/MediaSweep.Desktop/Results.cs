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
        JunkStat.Text = $"{junk:N0} likely junk";
        string[] labels = ["Exact duplicates", "Similar photos", "Similar videos", "Likely junk", "AI flags",
            "Not junk", "Unreadable", "All files"];
        int[] counts = [data.Exact.Count, data.Similar.Count, data.Videos.Count, junk, review.ModelFlags.Count(),
            review.NotJunk.Count, data.Errors.Count, data.Files.Count];
        int selected = Filter.SelectedIndex;
        if (selected < 0) selected = Array.FindIndex(counts, n => n > 0);
        _updating = true;
        Filter.Items.Clear();
        for (int i = 0; i < labels.Length; i++) Filter.Items.Add($"{labels[i]}  ({counts[i]:N0})");
        Filter.SelectedIndex = selected < 0 ? (int)Category.All : selected;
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

    private void RefreshRows(int index = 0)
    {
        if (_review is null) return;
        var category = (Category)Filter.SelectedIndex;
        JunkFilter.Visibility = Visible(category == Category.Junk);
        var rows = _review.Rows(category, Search.Text.Trim(), (int)Threshold.Value);
        GridResults.ItemsSource = rows;
        NoMatches.Visibility = Visible(rows.Count == 0);
        if (rows.Count > 0)
        {
            GridResults.SelectedIndex = Math.Clamp(index, 0, rows.Count - 1);
            GridResults.ScrollIntoView(GridResults.SelectedItem);
        }
        DetailPanel.Visibility = Visible(rows.Count > 0);
        PickShown.Visibility = Visible(category is not (Category.All or Category.Errors or Category.NotJunk));
        PickShown.Content = category is Category.Junk or Category.Model ? "Select shown" : "Select suggested";
        PickShown.IsEnabled = rows.Any(r => r.CanSelect && (r.Suggested || category is Category.Junk or Category.Model));
        UpdateCount();
    }

    private void ShowDetail(object sender, SelectionChangedEventArgs e)
    {
        var row = GridResults.SelectedItem as ResultRow;
        DetailPanel.DataContext = row;
        NotJunkButton.Visibility = Visible(row?.CanCorrect == true);
        NotJunkButton.Content = row?.NotJunk == true ? "Undo not junk" : "Not junk";
        NotJunkButton.ToolTip = row?.NotJunk == true
            ? "Restore the original findings for this file."
            : "Dismiss junk and AI flags and exclude this file from moves until you undo. Applies across scans while the file is unchanged.";
    }

    private void ToggleNotJunk(object sender, RoutedEventArgs e)
    {
        if (_busy || _review is null || _run is null || GridResults.SelectedItem is not ResultRow { CanCorrect: true } row) return;
        int index = GridResults.SelectedIndex;
        try { _store.SetNotJunk(_run, _review, row.File.Id, !row.NotJunk); }
        catch (Exception ex) { Alert("Could not save the review decision.\n\n" + ex.Message); return; }
        RefreshFilters(_review);
        RefreshRows(index);
        StatusText.Text = row.NotJunk
            ? $"Restored the original findings for {row.File.Name}."
            : $"Marked {row.File.Name} as not junk. To undo, choose Not junk in the findings list.";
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
        if (_review is null) return;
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
