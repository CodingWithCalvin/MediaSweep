using System.IO;
using System.Windows;

namespace MediaSweep.Desktop;

public partial class MainWindow
{
    private FrameworkElement? _returnPage;

    private void ShowSettings(object sender, RoutedEventArgs e)
    {
        if (_page == SettingsPage) return;
        _returnPage = _page;
        Workers.Text = _preferences.Threads.ToString();
        Similarity.Text = _preferences.Similarity.ToString();
        Exclusions.Text = string.Join(Environment.NewLine, _preferences.Excludes);
        DataLocation.Text = $"Local database   ·   {_store.Database.DatabasePath}\nReports   ·   {Path.Combine(_store.Root, "runs")}";
        ManagedPanel.LoadOptions(_preferences.Managed);
        EngineChoice.SelectedIndex = _preferences.UseLlama || _preferences.Model is null ? 1 : 0;
        Models.ItemsSource = _preferences.Model is null ? Array.Empty<string>() : new[] { _preferences.Model };
        Models.SelectedItem = _preferences.Model;
        ModelStatus.Text = "Check Ollama to list installed vision models. The optional Gemma download is about 3.4 GB.";
        ShowPage(SettingsPage);
    }

    private void Back(object sender, RoutedEventArgs e) => ShowPage(_returnPage ?? SetupPage);

    private void ChangeEngine(object sender, RoutedEventArgs e)
    {
        OllamaPanel.Visibility = Visible(EngineChoice.SelectedIndex == 0);
        ManagedPanel.Visibility = Visible(EngineChoice.SelectedIndex == 1);
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Workers.Text, out int workers) || workers is < 1 or > 64 ||
            !int.TryParse(Similarity.Text, out int similarity) || similarity is < 0 or > 20)
        {
            Alert("Use 1–64 parallel workers and a similarity distance between 0 and 20.");
            return;
        }
        try
        {
            var next = _preferences with
            {
                Threads = workers, Similarity = similarity, Excludes = Lines(Exclusions.Text),
                UseLlama = EngineChoice.SelectedIndex == 1,
                Managed = EngineChoice.SelectedIndex == 1 ? ManagedPanel.ReadOptions() : _preferences.Managed,
                Model = Models.SelectedItem as string
            };
            _store.SavePreferences(next);
            _preferences = next;
            UpdateEngine();
            Back(sender, e);
            StatusText.Text = "Settings saved. Changes apply to the next scan.";
        }
        catch (Exception ex) { Alert(ex.Message); }
    }

    private void OllamaSite(object sender, RoutedEventArgs e) => Launch("https://ollama.com/download/windows");
    private async void CheckModels(object sender, RoutedEventArgs e) => await ConnectAsync(false);
    private async void PrepareModel(object sender, RoutedEventArgs e)
    {
        if (Confirm("Ask Ollama to download Gemma 3 4B if needed? This uses about 3.4 GB of disk space."))
            await ConnectAsync(true);
    }

    private async Task ConnectAsync(bool prepare)
    {
        SetBusy(true);
        using var cancel = _cancel = new CancellationTokenSource();
        CancelModel.Visibility = Visibility.Visible;
        ModelStatus.Text = "Checking Ollama on this PC…";
        try
        {
            var updates = new Progress<string>(s => { if (_cancel == cancel) ModelStatus.Text = s; });
            var models = await Task.Run(async () =>
            {
                if (prepare) await _vision.PrepareAsync(updates, cancel.Token);
                return await _vision.ModelsAsync(true, cancel.Token);
            });
            var preferred = prepare ? LocalVision.DefaultModel : _preferences.Model;
            Models.ItemsSource = models;
            Models.SelectedItem = models.Contains(preferred) ? preferred : models.FirstOrDefault();
            ModelStatus.Text = models.Count == 0 ? "Ollama is running. Download Gemma or install a local vision model." :
                "Ollama is ready. Choose a model, save settings, then enable AI review on any scan.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { ModelStatus.Text = "Setup cancelled."; }
        catch (Exception ex) { ModelStatus.Text = ex.Message; }
        finally
        {
            _cancel = null;
            CancelModel.Visibility = Visibility.Collapsed;
            SetBusy(false);
        }
    }
}
