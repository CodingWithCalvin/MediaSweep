using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MediaSweep.Desktop;

public partial class MainWindow
{
    private List<MoveEntry>? _plan;
    private MoveBatch? CurrentBatch => BatchChoice.SelectedIndex > 0 ? _review!.Moves[BatchChoice.SelectedIndex - 1] : null;
    private void GoToMoves(object sender, RoutedEventArgs e) => ShowPage(MovesPage);

    private void ResetBatches(string? selectedId = null)
    {
        if (_review is null) return;
        _updating = true;
        BatchChoice.Items.Clear();
        BatchChoice.Items.Add("Pending moves");
        foreach (var batch in _review.Moves)
        {
            var active = batch.Entries.Count(e => !e.Restored);
            BatchChoice.Items.Add($"{batch.Created.ToLocalTime():MMM d, yyyy · HH:mm:ss}   ·   {active:N0} in quarantine   ·   " +
                $"{batch.Entries.Count - active:N0} restored   ·   {batch.Errors.Count:N0} issues");
        }
        _updating = false;
        BatchChoice.SelectedIndex = selectedId is null ? 0 : _review.Moves.FindIndex(b => b.Id == selectedId) + 1;
    }

    private void PickDestination(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a dedicated quarantine folder" };
        if (dialog.ShowDialog(this) != true) return;
        Destination.Text = dialog.FolderName;
        RefreshMoves(sender, e);
    }

    private void DestinationChanged(object sender, TextChangedEventArgs e)
    {
        if (_page != MovesPage) return;
        _plan = null;
        MoveGrid.ItemsSource = null;
        ApplyButton.IsEnabled = false;
        MoveHint.Text = "Refresh the preview to check this destination.";
        MoveIssues.Visibility = Visibility.Collapsed;
    }

    private void ChooseBatch(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && BatchChoice.SelectedIndex >= 0) RefreshMoves(sender, e);
    }

    private void Issues(string text)
    {
        MoveIssues.Text = text;
        MoveIssues.Visibility = Visible(text.Length > 0);
    }

    private string CheckedDestination()
    {
        var value = Destination.Text.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(value)) throw new ArgumentException("Enter a full path for quarantine.");
        var dest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        static bool Within(string folder, string path) =>
            (path.TrimEnd('\\') + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        if (Within(_store.Root, dest) || Within(dest, _store.Root) || _run!.Roots.Any(r => Within(dest, r)))
            throw new ArgumentException("Choose a dedicated folder separate from MediaSweep data and the source folders.");
        return dest;
    }

    private async void RefreshMoves(object sender, RoutedEventArgs e)
    {
        if (_review is null || _busy) return;
        var batch = CurrentBatch;
        DestinationPanel.Visibility = Visible(batch is null);
        RestoredColumn.Visibility = Visible(batch is not null);
        _plan = null;
        ApplyButton.IsEnabled = false;
        Issues("");
        if (batch is not null)
        {
            MoveGrid.ItemsSource = batch.Entries;
            var count = batch.Entries.Count(m => !m.Restored);
            MoveHint.Text = $"{FileCount(count)} in quarantine   ·   {batch.Destination}";
            ApplyButton.Content = "Undo move";
            ApplyButton.IsEnabled = count > 0;
            Issues(string.Join("\n", batch.Errors));
            return;
        }
        MoveGrid.ItemsSource = null;
        ApplyButton.Content = "Move to quarantine";
        var files = _review.SelectedFiles();
        if (files.Count == 0)
        {
            MoveHint.Text = _review.Moves.Count == 0 ? "Select files in Results to preview a move." :
                "No pending moves. Choose a previous move above to review or undo it.";
            return;
        }
        int clips = files.Count - _review.Selection.Count;
        MoveHint.Text = $"{FileCount(files.Count)}   ·   {ScanCommand.FormatBytes(files.Sum(f => f.Size))}" +
            (clips > 0 ? $"   ·   Includes {clips} linked Live Photo clips" : "");
        try
        {
            SetBusy(true);
            var dest = CheckedDestination();
            _plan = await Task.Run(() => MoveService.Preview(files, dest));
            MoveGrid.ItemsSource = _plan;
            ApplyButton.IsEnabled = true;
            var sets = _review.EntireSets(files);
            if (sets > 0) Issues($"All remaining copies in {sets} sets are selected. Check the list before moving.");
        }
        catch (Exception ex) { Issues(ex.Message); }
        finally { SetBusy(false); }
    }

    private async void ApplyMoves(object sender, RoutedEventArgs e)
    {
        if (_review is null || _run is null || _busy) return;
        var batch = CurrentBatch;
        var run = _run;
        try
        {
            if (batch is null)
            {
                if (_plan is not { } preview) return;
                var files = _review.SelectedFiles();
                var dest = CheckedDestination();
                int sets = _review.EntireSets(files);
                var warning = sets > 0 ? $"\n\nThis moves every remaining copy in {sets} sets." : "";
                if (!Confirm($"Move {FileCount(files.Count)} to quarantine?\n\n{dest}{warning}\n\nYou can undo this move from this scan.")) return;
                SetBusy(true);
                StatusText.Text = "Moving files to quarantine…";
                batch = await Task.Run(() => _store.Move(run, files, dest, preview));
                _preferences = _preferences with { Destination = dest };
                try { _store.SavePreferences(_preferences); }
                catch (Exception ex) { Alert("Could not save the destination preference.\n" + ex.Message); }
            }
            else
            {
                if (!Confirm($"Restore {FileCount(batch.Entries.Count(m => !m.Restored))}?\n\nOccupied paths will be skipped.")) return;
                SetBusy(true);
                StatusText.Text = "Restoring files…";
                batch = await Task.Run(() => _store.Undo(run, batch.Id));
            }
            // Only the journal determines which files moved, including after a partial failure.
            var moves = await Task.Run(() => _store.Moves(run));
            var refreshed = new Review(_review.Data, moves, _review.Selection.ToArray(), _review.Decisions);
            SetReview(refreshed);
            TrySaveSelection(run, refreshed.Selection);
            SetBusy(false);
            ResetBatches(batch.Id);
            StatusText.Text = $"{batch.Entries.Count(m => !m.Restored)} in quarantine   ·   {batch.Entries.Count(m => m.Restored)} restored   ·   {batch.Errors.Count} issues";
        }
        catch (Exception ex) { ApplyButton.IsEnabled = false; Alert(ex.Message); }
        finally { SetBusy(false); }
    }
}
