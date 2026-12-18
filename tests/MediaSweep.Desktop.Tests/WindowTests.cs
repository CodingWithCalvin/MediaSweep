using ImageMagick;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MediaSweep.Desktop.Tests;

// Optional interactive-desktop check. Render real WPF controls off screen in an isolated workspace.
internal sealed class WindowTests : Application
{
    private readonly string _work;
    private readonly string _output;
    private Exception? _failure;

    private WindowTests(string work, string output)
    {
        _work = work;
        _output = Directory.CreateDirectory(output).FullName;
    }

    public static void Run(string work, string output)
    {
        var test = new WindowTests(work, output);
        test.Resources = new ResourceDictionary { Source = new Uri("/MediaSweep.Desktop;component/Theme.xaml", UriKind.Relative) };
#pragma warning disable WPF0001 // Exercise the same ThemeMode as App.xaml.
        test.ThemeMode = ThemeMode.Dark;
#pragma warning restore WPF0001
        test.Run();
        if (test._failure is not null) throw test._failure;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            var library = Directory.CreateDirectory(Path.Combine(_work, "Pictures")).FullName;
            var original = Path.Combine(library, "Summer.jpg");
            var wallpaper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper", "Windows", "img0.jpg");
            if (File.Exists(wallpaper)) File.Copy(wallpaper, original);
            else
            {
                using var photo = new MagickImage(MagickColors.CornflowerBlue, 600, 400);
                photo.Write(original);
            }
            File.Copy(original, Path.Combine(library, "Summer - Copy.jpg"));
            var store = new ScanStore(Path.Combine(_work, "store"));
            var window = new MainWindow(store)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Width = 1440, Height = 920
            };
            window.Show();
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task Capture(string name)
            {
                await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                var image = new RenderTargetBitmap((int)window.Shell.ActualWidth, (int)window.Shell.ActualHeight, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(window.Shell);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(_output, name + ".png"));
                encoder.Save(file);
            }
            window.Sources.Text = library;
            window.ScanName.Text = "Pictures";
            await Capture("overview");
            Click(window.ScanButton);
            for (var i = 0; i < 200 && window.ResultsPage.Visibility != Visibility.Visible; i++) await Task.Delay(100);
            if (window.GridResults.Items.Count != 2) throw new Exception("Desktop scan failed. " + window.ActivityLog.Text);
            for (var i = 0; i < 80 && window.DetailPreview.Source is null; i++) await Task.Delay(100);
            if (window.DetailPreview.Source is null) throw new Exception("Preview did not load.");
            await Capture("results");
            window.Filter.SelectedIndex = (int)Category.All;
            if (window.GridResults.Items.Count != 2) throw new Exception("All files filter failed.");
            window.Search.Text = "Copy";
            if (window.GridResults.Items.Count != 1) throw new Exception("Search failed.");
            window.Search.Clear();
            window.Destination.Text = Path.Combine(_work, "quarantine");
            Click(window.MovesTab);
            for (var i = 0; i < 60 && !window.ApplyButton.IsEnabled; i++) await Task.Delay(100);
            if (window.MoveGrid.Items.Count != 1) throw new Exception("Move preview failed. " + window.MoveIssues.Text);
            await Capture("moves");
            Click(window.SettingsButton);
            window.EngineChoice.SelectedIndex = 1;
            window.ManagedPanel.Storage.Text = Path.Combine(_work, "models");
            window.ManagedPanel.Cpu.Text = "3";
            window.ManagedPanel.Model.Text = Path.Combine(_work, "test.gguf");
            window.ManagedPanel.Projector.Text = Path.Combine(_work, "mmproj-test.gguf");
            await Task.Delay(450);
            await Capture("settings");
            Click(window.SaveButton);
            var prefs = ScanStore.Read<Preferences>(store.SettingsFile);
            if (!prefs.UseLlama || prefs.Managed.CpuThreads != 3 || prefs.Managed.ModelFile != Path.Combine(_work, "test.gguf") ||
                prefs.Managed.ProjectorFile != Path.Combine(_work, "mmproj-test.gguf"))
                throw new Exception("Settings did not retain model, projector, or performance choices.");
            for (var i = 0; i < 60 && !window.RescanButton.IsEnabled; i++) await Task.Delay(100);
            Click(window.RescanButton);
            if (window.Sources.Text != library || window.UseVision.IsChecked != false)
                throw new Exception("Scan again must retain source and options.");
            window.UseVision.IsChecked = true;
            Click(window.ScanButton);
            for (var i = 0; i < 100 && window.ResultsPage.Visibility != Visibility.Visible; i++) await Task.Delay(100);
            if (window.History.Items.Count != 2 || !store.History(out _).First().Vision ||
                window.ResultWarning.Visibility != Visibility.Visible || window.GridResults.Items.Count != 2)
                throw new Exception("Repeat scan with an unavailable model did not preserve history and results.");
            Click(window.NewButton);
            if (window.UseVision.IsChecked != false) throw new Exception("AI must be opt-in.");
            window.Close();
        }
        catch (Exception ex) { _failure = ex; }
        finally { Shutdown(); }
    }
}
