using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MediaSweep.Desktop;

public partial class MainWindow : Window
{
    private readonly ScanStore _store;
    private readonly LocalVision _vision = new();
    private Preferences _preferences = new();
    private Run? _run;
    private Review? _review;
    private CancellationTokenSource? _cancel, _skip;
    private bool _busy, _updating;
    private FrameworkElement _page = null!;

    internal MainWindow(ScanStore store)
    {
        _store = store;
        InitializeComponent();
        ManagedPanel.BusyChanged += SetBusy;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Version.Text = "MEDIASWEEP   /   " + typeof(App).Assembly.GetName().Version?.ToString(3);
        try { _preferences = store.LoadPreferences(); }
        catch (Exception ex) { Alert("Using default settings.\n\n" + ex.Message); }
        var history = store.History(out int unreadable);
        foreach (var run in history) History.Items.Add(run);
        Setup(null);
        if (unreadable > 0) StatusText.Text = $"Could not load {unreadable} saved records. Original files remain in {_store.Root}.";
        else if (History.HasItems) History.SelectedIndex = 0;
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
        NewButton.IsEnabled = History.IsEnabled = SettingsButton.IsEnabled = !busy;
        Tabs.IsEnabled = RunButtons.IsEnabled = SetupPage.IsEnabled = MovesPage.IsEnabled = !busy;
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
        ScanName.Text = run?.Name ?? "";
        Sources.Text = run?.Library ?? "";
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

    private void UpdateHeader()
    {
        NoHistory.Visibility = Visible(!History.HasItems);
        TitleText.Text = _run?.Name ?? "New scan";
        SourceText.Text = _run is null ? "Photos and videos" : string.Join("   ·   ", _run.Roots);
        RunButtons.Visibility = Visible(_run is not null);
        FolderButton.Visibility = ReportButton.Visibility = Visible(_run?.Ready == true);
        CompleteButton.Visibility = Visible(_run?.Ready == true && _review is not null);
        CompleteButton.Content = _run?.Completed == true ? "Reopen scan" : "Mark complete";
        CompleteButton.ToolTip = _run?.Completed == true ? "Return this scan to Ready for review." :
            "Mark the review complete in history. Files and selections stay as they are.";
        ProgressTab.IsEnabled = _run is not null;
        ResultsTab.IsEnabled = MovesTab.IsEnabled = _review is not null;
        OverviewActivity.Text = _run is null ? "Choose a folder to find duplicates, similar shots and likely junk." :
            string.Join("\n\n", _run.Activity.TakeLast(3));
        ScanLabel.Text = _run is null ? "Start scan" : "Start new scan";
        UpdateEngine();
        if (_run is null) return;
        ScanName.Text = _run.Name;
        Sources.Text = _run.Library;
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
        _updating = true;
        try { History.Items.Refresh(); }
        finally { _updating = false; }
        UpdateHeader();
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
                SetReview(await Task.Run(() => _store.Open(run)));
                UpdateHeader();
                ShowPage(ResultsPage);
            }
        }
        catch (Exception ex) { Alert("Could not open this scan.\n\n" + ex.Message); }
        finally { SetBusy(false); }
    }

    private static string[] Lines(string input) => input.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void PickFolders(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose folders to scan", Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        Sources.Text = string.Join(Environment.NewLine, Lines(Sources.Text).Concat(dialog.FolderNames).Distinct(StringComparer.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(ScanName.Text)) ScanName.Text = new DirectoryInfo(dialog.FolderNames[0]).Name;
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
            History.Items.Insert(0, run);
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
            History.Items.Refresh();
            UpdateHeader();
            if (run.Ready)
            {
                SetReview(await Task.Run(() => _store.Open(run)));
                UpdateHeader();
                ShowPage(ResultsPage);
                StatusText.Text = $"Scan complete in {ProgressBar.Fmt(clock.Elapsed)}   ·   " + StatusText.Text;
            }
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
