using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MediaSweep.Desktop;

public partial class ManagedSettings : UserControl
{
    private ManagedOptions _loaded = new();
    private CancellationTokenSource? _search, _setup;
    private string? _listedFolder;
    private bool _loading;
    internal event Action<bool>? BusyChanged;

    public ManagedSettings()
    {
        InitializeComponent();
        ProfileName.Text = ManagedDownloads.ProfileName;
        ServerMode.SelectionChanged += (_, _) => UpdateMode();
        Storage.TextChanged += (_, _) => RefreshFiles();
        Gpu.TextChanged += (_, _) => RefreshFiles(runtimeOnly: true);
        IsVisibleChanged += (_, _) => RefreshFiles();
        Downloads.Checked += (_, _) => UpdatePermissions();
        Downloads.Unchecked += (_, _) => UpdatePermissions();
    }

    internal void LoadOptions(ManagedOptions options)
    {
        _loading = true;
        _loaded = options;
        ServerMode.SelectedIndex = options.UseExisting ? 1 : 0;
        Port.Text = options.Port.ToString();
        TimeoutEntry.Text = options.TimeoutSeconds.ToString();
        Storage.Text = options.ModelDirectory;
        Model.Text = options.ModelFile;
        Projector.Text = options.ProjectorFile;
        Cpu.Text = options.CpuThreads.ToString();
        Prompt.Text = options.PromptThreads.ToString();
        Gpu.Text = options.GpuLayers.ToString();
        ContextTokens.Text = options.ContextSize.ToString();
        Downloads.IsChecked = options.AllowDownloads;
        Experimental.IsChecked = options.AllowExperimental;
        Automatic.IsChecked = options.AutoDownloadMissing;
        Feedback.Visibility = Visibility.Collapsed;
        _loading = false;
        UpdatePermissions();
        UpdateMode();
    }

    private void UpdatePermissions()
    {
        bool enabled = Downloads.IsChecked == true;
        if (!enabled) Experimental.IsChecked = Automatic.IsChecked = false;
        PrepareProfile.Content = enabled ? "Download / verify profile and runtime" : "Verify profile and runtime";
        PrepareRuntime.Content = enabled ? "Download / verify runtime only" : "Verify runtime only";
    }

    private void UpdateMode()
    {
        bool existing = ServerMode.SelectedIndex == 1;
        PortPanel.Visibility = existing ? Visibility.Visible : Visibility.Collapsed;
        ManagedPanel.Visibility = existing ? Visibility.Collapsed : Visibility.Visible;
        ConnectionHint.Text = existing
            ? "Start a vision model with its matching --mmproj file on 127.0.0.1. MediaSweep sends reduced photos to this port and leaves your server running."
            : "MediaSweep starts a private server on this PC for each AI review and stops it afterwards. The timeout applies to each photo.";
        RefreshFiles();
    }

    internal ManagedOptions ReadOptions()
    {
        int timeout = Number(TimeoutEntry, "Request timeout", 1, 3600);
        if (ServerMode.SelectedIndex == 1)
            return _loaded with { UseExisting = true, Port = Number(Port, "Local port", 1, 65535), TimeoutSeconds = timeout };

        var model = Model.Text.Trim().Trim('"');
        var projector = Projector.Text.Trim().Trim('"');
        if (model.Length > 0 || projector.Length > 0)
        {
            if (!IsGguf(model) || !IsGguf(projector))
                throw new ArgumentException("Choose full paths to both GGUF files, or leave both blank to use the pinned profile.");
            if (Path.GetFullPath(model).Equals(Path.GetFullPath(projector), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a separate vision projector for this model.");
        }

        return RuntimeOptions() with
        {
            ModelFile = model, ProjectorFile = projector, TimeoutSeconds = timeout,
            CpuThreads = Number(Cpu, "Generation threads", 1, 1024),
            PromptThreads = Number(Prompt, "Prompt threads", 0, 1024),
            ContextSize = Number(ContextTokens, "Context tokens", 1024, 131072)
        };
    }

    private static bool IsGguf(string path) => Path.IsPathFullyQualified(path) &&
        Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase);

    private ManagedOptions RuntimeOptions()
    {
        var directory = Storage.Text.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Enter the full path to the model storage folder.");
        return _loaded with
        {
            UseExisting = false,
            ModelDirectory = Path.GetFullPath(directory),
            GpuLayers = Number(Gpu, "GPU layers", 0, 1024),
            AllowDownloads = Downloads.IsChecked == true,
            AllowExperimental = Experimental.IsChecked == true,
            AutoDownloadMissing = Automatic.IsChecked == true
        };
    }

    private static int Number(TextBox entry, string label, int min, int max) =>
        int.TryParse(entry.Text, out int n) && n >= min && n <= max ? n :
            throw new ArgumentException($"{label} must be a whole number between {min} and {max}.");

    private void SetContext(object sender, RoutedEventArgs e) => ContextTokens.Text = (string)((Button)sender).Tag;

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Model storage folder", InitialDirectory = Storage.Text };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Storage.Text = dialog.FolderName;
    }

    private void BrowseModel(object sender, RoutedEventArgs e) => Browse(Model, "Choose the vision model");
    private void BrowseProjector(object sender, RoutedEventArgs e) => Browse(Projector, "Choose the matching vision projector");

    private void Browse(ComboBox entry, string title)
    {
        var dialog = new OpenFileDialog { Title = title, InitialDirectory = Storage.Text, Filter = "GGUF files (*.gguf)|*.gguf" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) entry.Text = dialog.FileName;
    }

    private sealed record Choice(string Name, string Path)
    {
        public override string ToString() => Path;
    }

    private static List<Choice> Discover(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return [];
        var search = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        var files = new List<Choice>();
        foreach (string path in Directory.EnumerateFiles(directory, "*", search))
        {
            ct.ThrowIfCancellationRequested();
            if (IsGguf(path)) files.Add(new(Path.GetRelativePath(directory, path), path));
        }
        return files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void RefreshList(object sender, RoutedEventArgs e) => RefreshFiles();

    private async void RefreshFiles(bool runtimeOnly = false)
    {
        _search?.Cancel();
        if (_loading || !IsVisible || ServerMode.SelectedIndex == 1 || _setup is not null) return;
        using var search = _search = new CancellationTokenSource();
        var ct = search.Token;
        try
        {
            // Avoid walking the storage folder on every keystroke.
            await Task.Delay(250, ct);
            var options = RuntimeOptions();
            var installation = await Task.Run(() => ManagedDownloads.Installation(options), ct);
            ct.ThrowIfCancellationRequested();
            RuntimeStatus.Text = installation.Status;
            RuntimePath.Text = installation.InstalledPath;
            if (runtimeOnly && _listedFolder == options.ModelDirectory) return;
            _listedFolder = null;
            DiscoveryHint.Text = "Looking for GGUF files…";
            var files = await Task.Run(() => Discover(options.ModelDirectory, ct), ct);
            ct.ThrowIfCancellationRequested();
            bool IsProjector(Choice file) => Path.GetFileName(file.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(file.Path).Contains("projector", StringComparison.OrdinalIgnoreCase);
            SetChoices(Model, files.Where(f => !IsProjector(f)).ToList());
            SetChoices(Projector, files.Where(IsProjector).ToList());
            _listedFolder = options.ModelDirectory;
            DiscoveryHint.Text = files.Count == 0 ? "No local GGUF files found. Browse for files or prepare the pinned profile." :
                $"Found {files.Count:N0} GGUF files. Choose a vision model and its matching projector.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _listedFolder = null;
            RuntimeStatus.Text = "Check the model folder and GPU layers.";
            RuntimePath.Text = "";
            DiscoveryHint.Text = ex.Message;
        }
        finally
        {
            if (_search == search) _search = null;
        }
    }

    private static void SetChoices(ComboBox picker, List<Choice> files)
    {
        // Keep a custom path or an unfinished edit when the folder search completes.
        var current = picker.Text;
        picker.ItemsSource = files;
        picker.Text = current;
    }

    private void CancelSetup(object sender, RoutedEventArgs e)
    {
        Stop.IsEnabled = false;
        _setup?.Cancel();
    }

    private async void Prepare(object sender, RoutedEventArgs e)
    {
        if (_setup is not null) return;
        _search?.Cancel();
        using var setup = _setup = new CancellationTokenSource();
        bool profile = sender == PrepareProfile;
        try
        {
            BusyChanged?.Invoke(true);
            Connection.IsEnabled = ModelCard.IsEnabled = Performance.IsEnabled = SetupControls.IsEnabled = false;
            Stop.IsEnabled = true;
            Feedback.Visibility = Stop.Visibility = Visibility.Visible;
            SetupStatus.Text = "Checking installed files…";
            Feedback.BringIntoView();
            var options = RuntimeOptions();
            var updates = new Progress<string>(message => { if (_setup == setup) SetupStatus.Text = message; });
            if (profile)
            {
                var files = await Task.Run(() => ManagedDownloads.DownloadAsync(options, updates, setup.Token));
                Model.Text = files.Model;
                Projector.Text = files.Projector;
                SetupStatus.Text = "Model, projector and runtime verified. Save settings to use this profile.";
            }
            else
            {
                await Task.Run(() => ManagedDownloads.RuntimeAsync(options, updates, setup.Token));
                SetupStatus.Text = "Runtime verified. Save settings to apply your changes.";
            }
        }
        catch (OperationCanceledException) when (setup.IsCancellationRequested) { SetupStatus.Text = "Setup cancelled."; }
        catch (Exception ex) { SetupStatus.Text = ex.Message; }
        finally
        {
            _setup = null;
            Stop.Visibility = Visibility.Collapsed;
            Connection.IsEnabled = ModelCard.IsEnabled = Performance.IsEnabled = SetupControls.IsEnabled = true;
            BusyChanged?.Invoke(false);
            RefreshFiles();
        }
    }
}
