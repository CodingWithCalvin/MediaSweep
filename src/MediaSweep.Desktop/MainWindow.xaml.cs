using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace MediaSweep.Desktop;

public partial class MainWindow : Window
{
    private readonly ScanStore _store;
    private readonly ListCollectionView _historyView;
    private readonly LocalVision _vision = new();
    private Preferences _preferences = new();
    private Run? _run;
    private Review? _review;
    private CancellationTokenSource? _cancel, _skip;
    private bool _busy, _updating;
    private bool _customScanName;
    private FrameworkElement _page = null!;
    internal ObservableCollection<Run> Runs { get; }

    internal MainWindow(ScanStore store)
    {
        _store = store;
        InitializeComponent();
        Sources.TextChanged += (_, _) =>
        {
            if (!_customScanName) ScanName.Text = SuggestedScanName();
        };
        ScanName.TextChanged += (_, _) =>
            _customScanName = !string.IsNullOrWhiteSpace(ScanName.Text) && ScanName.Text != SuggestedScanName();
        ManagedPanel.BusyChanged += SetBusy;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Version.Text = "MEDIASWEEP   /   " + typeof(App).Assembly.GetName().Version?.ToString(3);
        try { _preferences = store.LoadPreferences(); }
        catch (Exception ex) { Alert("Using default settings.\n\n" + ex.Message); }
        Runs = new(store.History(out int unreadable));
        _historyView = new ListCollectionView(Runs)
        {
            Filter = item => ShowArchived.IsChecked == true || !((Run)item).Completed,
            SortDescriptions =
            {
                new(nameof(Run.Completed), ListSortDirection.Descending),
                new(nameof(Run.Started), ListSortDirection.Descending)
            }
        };
        History.ItemsSource = _historyView;
        Setup(null);
        // Finish initialization before a history selection can start an asynchronous report load.
        History.SelectionChanged += OpenRun;
        if (unreadable > 0) StatusText.Text = $"Could not load {unreadable} saved records. Original files remain in {_store.Root}.";
        else if (History.Items.Count > 0) History.SelectedIndex = 0;
    }

    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void ExitApp(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            StatusText.Text = _cancel is null ? "Wait for the current operation to finish." : "Cancel the current operation before closing.";
            return;
        }
        _vision.Dispose();
    }

    private void Alert(string text)
    {
        StatusText.Text = text;
        MessageBox.Show(this, text, "MediaSweep", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private bool Confirm(string text) => MessageBox.Show(this, text, "MediaSweep", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Navigate(object sender, RoutedEventArgs e) => ShowPage((FrameworkElement)FindName((string)((Button)sender).Tag));
    private void ShowPage(FrameworkElement page)
    {
        _page = page;
        foreach (FrameworkElement candidate in Pages.Children) candidate.Visibility = Visible(page == candidate);
        foreach (Button button in Tabs.Children)
            button.Style = (Style)FindResource(page.Name == (string)button.Tag ? "WorkspaceTabActive" : "WorkspaceTab");
        Header.Visibility = Visible(page != SettingsPage);
        SettingsButton.Style = (Style)FindResource(page == SettingsPage ? "NavActive" : "NavButton");
        if (page == MovesPage) ResetBatches();
        FooterMode.Text = page == MovesPage ? "QUARANTINE" : page == SettingsPage ? "SETTINGS" :
            page == ResultsPage ? "REVIEW" : "PREVIEW ONLY";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        NewButton.IsEnabled = History.IsEnabled = ShowArchived.IsEnabled = SettingsButton.IsEnabled = !busy;
        Tabs.IsEnabled = RunButtons.IsEnabled = DeleteButton.IsEnabled = !busy;
        SetupPage.IsEnabled = ResultsPage.IsEnabled = MovesPage.IsEnabled = !busy;
        SaveButton.IsEnabled = BackButton.IsEnabled = ModelButtons.IsEnabled = Models.IsEnabled = !busy;
        EngineChoice.IsEnabled = !busy;
    }

    private void NewScan(object sender, RoutedEventArgs e) => Setup(null);
    private void SetupAgain(object sender, RoutedEventArgs e) => Setup(_run);

    private void Setup(Run? run)
    {
        History.UnselectAll();
        _run = null;
        SetReview(null);
        Sources.Text = run?.Library ?? "";
        ScanName.Text = run?.Name ?? "";
        IncludeVideos.IsChecked = run?.Videos ?? true;
        IncludeCloud.IsChecked = run?.Cloud ?? false;
        CheckRotation.IsChecked = run?.Options.CheckRotation ?? true;
        UseVision.IsChecked = run?.Vision ?? false;
        UpdateHeader();
        ShowPage(SetupPage);
        StatusText.Text = run is null ? "Ready to scan" : "Adjust the options and start a new scan. The previous report is saved.";
    }

    private void UpdateEngine()
    {
        EngineInfo.Text = $"Similarity {_preferences.Similarity} · {_preferences.Threads} workers\n" +
            (VideoAnalyzer.TryCreate(null) is null ? "Videos · exact matches only" : "Video analysis available") +
            "\n" + (_preferences.ModelName ?? "No model selected");
        ModelHint.Text = _preferences.ModelName is null ? "Choose a local vision model in Settings to use AI review." :
            $"{_preferences.ModelName} checks framing and lens obstructions. This can add time.";
    }

    private void UpdateHistoryHeader()
    {
        int archived = Runs.Count(run => run.Completed);
        ShowArchived.Content = $"Show archived ({archived:N0})";
        ShowArchived.Visibility = Visible(archived > 0);
        NoHistory.Visibility = Visible(History.Items.Count == 0);
        NoHistory.Text = archived > 0 ? "All scans are archived. Choose Show archived to see them." :
            "Your scans will appear here.";
    }

    private void ChangeArchivedVisibility(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        RefreshHistory();
        if (_run is null && _page == SetupPage)
            StatusText.Text = ShowArchived.IsChecked == true
                ? "Archived scans appear first. Select one to view its results or reopen it."
                : "Ready to scan";
    }

    private void RefreshHistory(bool hideArchived = false)
    {
        _updating = true;
        try
        {
            if (hideArchived || !Runs.Any(run => run.Completed)) ShowArchived.IsChecked = false;
            // The checkbox and run status change outside the collection. Refresh the view
            // itself so WPF reevaluates its filter instead of just redrawing existing rows.
            _historyView.Refresh();
            History.SelectedItem = _run is not null && _historyView.Contains(_run) ? _run : null;
        }
        finally { _updating = false; }

        if (_run is not null && History.SelectedItem is null)
        {
            Setup(null);
            return;
        }
        UpdateHistoryHeader();
        if (ShowArchived.IsChecked == true && History.Items.Count > 0) History.ScrollIntoView(History.Items[0]);
        else if (_run is not null) History.ScrollIntoView(_run);
    }

    private void UpdateHeader()
    {
        UpdateHistoryHeader();
        TitleText.Text = _run?.Name ?? "New scan";
        SourceText.Text = _run is null ? "Photos and videos" : string.Join("   ·   ", _run.Roots);
        RunButtons.Visibility = DeleteButton.Visibility = Visible(_run is not null);
        FolderButton.Visibility = ReportButton.Visibility = Visible(_run?.Ready == true);
        CompleteButton.Visibility = Visible(_run?.Ready == true && _review is not null);
        CompleteButton.Content = _run?.Completed == true ? "Reopen scan" : "Complete & archive";
        CompleteButton.ToolTip = _run?.Completed == true ? "Return this scan to active history for review." :
            "Hide this scan from active history and keep its reports, selections and undo options.";
        ProgressTab.IsEnabled = _run is not null;
        ResultsTab.IsEnabled = MovesTab.IsEnabled = _review is not null;
        OverviewActivity.Text = _run is null ? "Choose a folder to find duplicates, similar shots and likely junk." :
            string.Join("\n\n", _run.Activity.TakeLast(3));
        ScanLabel.Text = _run is null ? "Start scan" : "Start new scan";
        UpdateEngine();
        if (_run is null) return;
        Sources.Text = _run.Library;
        ScanName.Text = _run.Name;
        IncludeVideos.IsChecked = _run.Videos;
        IncludeCloud.IsChecked = _run.Cloud;
        CheckRotation.IsChecked = _run.CheckRotation;
        UseVision.IsChecked = _run.Vision;
        ActivityLog.Text = string.Join(Environment.NewLine, _run.Activity);
        Stage.Text = _run.Status;
        Meter.IsIndeterminate = false;
        Meter.Maximum = 1;
        Meter.Value = _run.Ready ? 1 : 0;
        CancelScan.Visibility = SkipVision.Visibility = Visibility.Collapsed;
        StatusText.Text = $"{_run.Status}   ·   {_run.Date}   ·   " +
            (_run.CheckRotation ? "Rotation check on   ·   " : "") +
            (_run.Vision ? "AI review on" : "AI review off") + (_run.Warning is null ? "" : "   ·   See warnings");
    }

    private void ToggleComplete(object sender, RoutedEventArgs e)
    {
        if (_busy || _review is null || _run is not { Ready: true } run) return;
        try { _store.SetCompleted(run, !run.Completed); }
        catch (Exception ex) { Alert("Could not update the scan status.\n\n" + ex.Message); return; }
        RefreshHistory(hideArchived: true);
        if (run.Completed) StatusText.Text = $"Archived {run.Name}. Choose Show archived to reopen it.";
        else UpdateHeader();
    }

    private async void DeleteScan(object sender, RoutedEventArgs e)
    {
        if (_busy || _run is not { } run || run.Status == "Scanning") return;
        SetBusy(true);
        try
        {
            int pending = await Task.Run(() => _store.PendingUndoCount(run));
            var warning = pending == 0 ? "" :
                $"\n\nYou’ll lose Undo move for {pending:N0} {(pending == 1 ? "file" : "files")} still listed in quarantine. " +
                "Keep the scan archived to preserve that option.";
            if (!Confirm($"Permanently delete the scan “{run.Name}” from {run.Date}?\n\n" +
                "This removes the scan, its reports, selections and move history. " +
                "Your original, edited and quarantined files stay in place." + warning +
                "\n\nThis cannot be undone.")) return;

            StatusText.Text = "Deleting scan…";
            var cleanupWarning = await Task.Run(() => _store.DeleteRun(run));
            Runs.Remove(run);
            RefreshHistory();
            StatusText.Text = $"Deleted scan “{run.Name}”. All media files were kept.";
            if (cleanupWarning is not null) Alert(cleanupWarning);
        }
        catch (Exception ex) { Alert("Could not delete the scan.\n\n" + ex.Message); }
        finally { SetBusy(false); }
    }

    private async void OpenRun(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || _updating || History.SelectedItem is not Run run) return;
        SetBusy(true);
        try
        {
            SetReview(null);
            _run = run;
            ShowPage(ProgressPage);
            UpdateHeader();
            if (run.Ready)
            {
                StatusText.Text = "Loading report…";
                await LoadResultsAsync(run);
            }
        }
        catch (Exception ex) { Alert("Could not open this scan.\n\n" + ex.Message); }
        finally { SetBusy(false); }
    }

    private async Task<bool> LoadResultsAsync(Run run)
    {
        var review = await Task.Run(() => _store.Open(run));
        // A late result must never attach to a new scan or to an empty setup form.
        if (!ReferenceEquals(_run, run)) return false;
        SetReview(review);
        UpdateHeader();
        ShowPage(ResultsPage);
        return true;
    }

    private static string[] Lines(string input) => input.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private string SuggestedScanName()
    {
        var first = Lines(Sources.Text).FirstOrDefault()?.Trim('"');
        if (string.IsNullOrEmpty(first) || !Path.IsPathFullyQualified(first)) return "";
        // Paths can be incomplete while typing. StartScan validates them before scanning.
        try { return new DirectoryInfo(first).Name; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return ""; }
    }

    private void PickFolders(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose folders to scan", Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        Sources.Text = string.Join(Environment.NewLine, Lines(Sources.Text).Concat(dialog.FolderNames).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private async void StartScan(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (UseVision.IsChecked == true && _preferences.ModelName is null)
        {
            ShowSettings(sender, e);
            StatusText.Text = "Choose a local vision model and save settings, or turn off AI review for this scan.";
            return;
        }

        try
        {
            var roots = Lines(Sources.Text).Select(p => p.Trim('"')).ToArray();
            if (roots.Length == 0 || roots.Any(p => !Path.IsPathFullyQualified(p)))
                throw new ArgumentException("Choose at least one folder or enter its full path.");
            roots = roots.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var name = ScanName.Text.Trim();
            if (name.Length == 0) name = new DirectoryInfo(roots[0]).Name;
            var run = new Run(Guid.NewGuid().ToString("N"), name, roots, IncludeVideos.IsChecked == true,
                IncludeCloud.IsChecked == true, UseVision.IsChecked == true,
                _preferences with { CheckRotation = CheckRotation.IsChecked == true }, DateTimeOffset.Now);
            SetBusy(true);
            _run = run;
            SetReview(null);
            Runs.Insert(0, run);
            History.SelectedItem = run;
            History.ScrollIntoView(run);
            UpdateHeader();
            ShowPage(ProgressPage);
            CancelScan.Visibility = Visibility.Visible;
            CancelScan.IsEnabled = true;
            SkipVision.Visibility = Visible(run.Vision);
            SkipVision.IsEnabled = true;
            using var cancel = _cancel = new CancellationTokenSource();
            using var skip = _skip = new CancellationTokenSource();
            var clock = Stopwatch.StartNew();
            string? last = null;
            IProgress<ScanProgress> progress = new Progress<ScanProgress>(p =>
            {
                if (_cancel != cancel || cancel.IsCancellationRequested) return;
                if (last != p.Stage)
                {
                    ActivityLog.AppendText($"{DateTime.Now:HH:mm:ss}    {p.Stage}\n");
                    ActivityLog.ScrollToEnd();
                    last = p.Stage;
                }
                Stage.Text = p.Stage + (p.Total is int total ? $"   ·   {p.Completed:N0} / {total:N0}" :
                    p.Completed > 0 ? $"   ·   {p.Completed:N0}" : "");
                Meter.IsIndeterminate = p.Total is null;
                Meter.Maximum = Math.Max(1, p.Total ?? 1);
                Meter.Value = p.Completed;
                StatusText.Text = "Scanning   ·   " + ProgressBar.Fmt(clock.Elapsed);
                if (p.Stage == "Writing report") SkipVision.Visibility = Visibility.Collapsed;
            });
            await Task.Run(() => _store.ScanAsync(run, _vision, progress.Report, cancel.Token, skip.Token));
            _cancel = _skip = null;
            _historyView.Refresh();
            UpdateHeader();
            if (run.Ready && await LoadResultsAsync(run))
                StatusText.Text = $"Scan complete in {ProgressBar.Fmt(clock.Elapsed)}   ·   " + StatusText.Text;
        }
        catch (Exception ex)
        {
            if (_run?.Status == "Scanning") _run.Status = "Scan failed";
            if (_busy) UpdateHeader();
            Alert(ex.Message);
        }
        finally { _cancel = _skip = null; SetBusy(false); }
    }

    private void SkipReview(object sender, RoutedEventArgs e)
    {
        _skip?.Cancel();
        SkipVision.IsEnabled = false;
        StatusText.Text = "Skipping remaining AI checks. Standard analysis will finish.";
    }

    private void CancelWork(object sender, RoutedEventArgs e)
    {
        _cancel?.Cancel();
        CancelScan.IsEnabled = false;
        StatusText.Text = "Cancelling…";
    }

    private void Launch(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Alert(ex.Message); }
    }
    private void OpenReport(object sender, RoutedEventArgs e) => Launch(Path.Combine(_store.Folder(_run!), "report.html"));
    private void OpenFolder(object sender, RoutedEventArgs e) => Launch(_store.Folder(_run!));
}
