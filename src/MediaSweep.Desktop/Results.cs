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
        int junk = data.Junk.Count(id => data.Files[id].Junk >= 0.5);
        int flagged = data.Files.Count(f => f.Review?.Flagged == true);
        TotalStat.Text = FileCount(count);
        TotalStat.ToolTip = $"{data.Stats.Photos:N0} photos · {data.Stats.Videos:N0} videos · {ScanCommand.FormatBytes(data.Stats.Bytes)}";
        ExactStat.Text = $"{copies:N0} {(copies == 1 ? "copy" : "copies")} · {ScanCommand.FormatBytes(data.Stats.Wasted)}";
        int similar = data.Similar.Count + data.Videos.Count;
        SimilarStat.Text = $"{similar:N0} similar {(similar == 1 ? "set" : "sets")}";
        JunkStat.Text = $"{junk:N0} likely junk";
        var warnings = new List<string>();
        if (_run?.Warning is { } warning) warnings.Add(warning);
        if (data.Stats.Videos > 0 && !data.Stats.VideosAnalyzed) warnings.Add("Install ffmpeg for video previews and similarity checks.");
        if (data.Stats.SkippedCloudOnly > 0) warnings.Add($"Skipped {data.Stats.SkippedCloudOnly:N0} cloud-only files.");
        ResultWarning.Text = string.Join("  ", warnings);
        ResultWarning.Visibility = Visible(warnings.Count > 0);
        string[] labels = ["Exact duplicates", "Similar photos", "Similar videos", "Likely junk", "AI flags", "Unreadable", "All files"];
        int[] counts = [data.Exact.Count, data.Similar.Count, data.Videos.Count, junk, flagged, data.Errors.Count, count];
        for (int i = 0; i < labels.Length; i++) Filter.Items.Add($"{labels[i]}  ({counts[i]:N0})");
        Filter.SelectedIndex = count == 0 ? (int)Category.All : Array.FindIndex(counts, n => n > 0);
        Destination.Text = review.Moves.FirstOrDefault()?.Destination ??
            (_preferences.Destination.Length > 0 ? _preferences.Destination :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MediaSweep-Quarantine"));
    }

    private static string FileCount(int count) => count == 1 ? "1 file" : $"{count:N0} files";

    private void ClearSearch(object sender, RoutedEventArgs e) => Search.Clear();
    private void FilterResults(object sender, RoutedEventArgs e)
    {
        if (_updating || _review is null || Filter.SelectedIndex < 0) return;
        var category = (Category)Filter.SelectedIndex;
        JunkFilter.Visibility = Visible(category == Category.Junk);
        var rows = _review.Rows(category, Search.Text.Trim(), (int)Threshold.Value);
        GridResults.ItemsSource = rows;
        NoMatches.Visibility = Visible(rows.Count == 0);
        if (rows.Count > 0)
        {
            GridResults.SelectedIndex = 0;
            GridResults.ScrollIntoView(rows[0]);
        }
        DetailPanel.Visibility = Visible(rows.Count > 0);
        PickShown.Visibility = Visible(category is not (Category.All or Category.Errors));
        PickShown.Content = category is Category.Junk or Category.Model ? "Select shown" : "Select suggested";
        PickShown.IsEnabled = rows.Any(r => r.CanSelect);
        UpdateCount();
    }

    private void ShowDetail(object sender, SelectionChangedEventArgs e) => DetailPanel.DataContext = GridResults.SelectedItem;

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
        try { ScanStore.Write(_store.SelectionFile(_run!), _review!.Selection); }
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
