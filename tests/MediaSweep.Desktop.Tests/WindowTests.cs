using ImageMagick;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MediaSweep.Desktop.Tests;

// Optional interactive-desktop check. Render real WPF controls off screen in an isolated workspace.
internal static class WindowTests
{
    public static void Run(string work, string output)
    {
        var app = new App();
        app.InitializeComponent();
        Directory.CreateDirectory(output);
        var store = new ScanStore(Path.Combine(work, "store"));
        MainWindow CreateWindow() => new(store)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Width = 1440, Height = 920
        };
        var window = CreateWindow();
        Exception? failure = null;
        window.Loaded += async (_, _) =>
        {
            try { await ExerciseAsync(); }
            catch (Exception ex) { failure = ex; }
            finally { app.Shutdown(); }
        };
        app.Run(window);
        if (failure is not null) throw failure;

        async Task ExerciseAsync()
        {
            var library = Directory.CreateDirectory(Path.Combine(work, "Pictures")).FullName;
            var original = Path.Combine(library, "Summer.jpg");
            var wallpaper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper", "Windows", "img0.jpg");
            if (File.Exists(wallpaper)) File.Copy(wallpaper, original);
            else
            {
                using var photo = new MagickImage(MagickColors.CornflowerBlue, 600, 400);
                photo.Write(original);
            }
            File.Copy(original, Path.Combine(library, "Summer - Copy.jpg"));
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void CheckLabel(CheckBox box)
            {
                static double Luminance(Brush brush)
                {
                    var color = ((SolidColorBrush)brush).Color;
                    return 0.2126 * color.ScR + 0.7152 * color.ScG + 0.0722 * color.ScB;
                }
                var panel = (Brush)window.FindResource("PanelBrush");
                if ((Luminance(box.Foreground) + 0.05) / (Luminance(panel) + 0.05) < 4.5)
                    throw new Exception($"Low contrast on {box.Content}.");
            }
            async Task Capture(string name, FrameworkElement? target = null)
            {
                target ??= window.Shell;
                await window.Dispatcher.InvokeAsync(target.UpdateLayout, DispatcherPriority.ApplicationIdle);
                var image = new RenderTargetBitmap((int)target.ActualWidth, (int)target.ActualHeight, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(target);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(output, name + ".png"));
                encoder.Save(file);
            }
            void CheckBrowser(int count)
            {
                if (window.ResultFiles.Count != count || window.DetailPanel.IsVisible || window.DetailPanel.DataContext is not null)
                    throw new Exception($"Expected {count} tiles with the photo preview closed. " + window.ActivityLog.Text);
            }
            static T? FindTileControl<T>(DependencyObject node, ResultRow row, string name) where T : FrameworkElement
            {
                if (node is T control && control.Name == name && ReferenceEquals(control.DataContext, row)) return control;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (FindTileControl<T>(VisualTreeHelper.GetChild(node, i), row, name) is { } child) return child;
                return null;
            }
            async Task ClickTileAsync(int id, string name, string label, int remaining)
            {
                await window.Dispatcher.InvokeAsync(window.GridResults.UpdateLayout, DispatcherPriority.ApplicationIdle);
                var row = window.ResultFiles.Single(r => r.File.Id == id);
                if (FindTileControl<Button>(window.GridResults, row, name) is not { IsVisible: true, IsEnabled: true } target ||
                    !Equals(target.Content, label))
                    throw new Exception($"Missing {label} action on the {row.File.Name} tile.");
                Click(target);
                CheckBrowser(remaining);
            }
            int JunkCount() => ((ResultFilter)window.Filter.Items[(int)Category.Junk]).Count;
            async Task PreviewAsync(ResultRow row, Button? navigate = null)
            {
                if (navigate is null) window.OpenPreview(row);
                else Click(navigate);
                for (var i = 0; i < 80 && window.DetailPreview.Source is null; i++) await Task.Delay(100);
                if (!window.DetailPanel.IsVisible || !ReferenceEquals(window.DetailPanel.DataContext, row) || window.DetailPreview.Source is null)
                    throw new Exception("The selected photo did not open in the preview.");
            }
            var albums = Directory.CreateDirectory(Path.Combine(work, "Albums")).FullName;
            window.Sources.Text = library + Path.DirectorySeparatorChar;
            if (window.ScanName.Text != "Pictures") throw new Exception("Use the folder name even with a trailing slash.");
            window.Sources.Text = albums;
            if (window.ScanName.Text != "Albums") throw new Exception("The default scan name must follow the first folder.");
            const string customName = "Summer photos";
            window.ScanName.Text = customName;
            window.Sources.Text = library;
            if (window.ScanName.Text != customName) throw new Exception("Editing the first folder replaced a custom scan name.");
            window.Sources.AppendText(Environment.NewLine + albums);
            if (window.ScanName.Text != customName) throw new Exception("Adding a folder replaced a custom scan name.");
            window.Sources.Text = library;
            await Capture("overview");
            CheckLabel(window.IncludeVideos);
            CheckLabel(window.IncludeCloud);
            CheckLabel(window.UseVision);
            Click(window.ScanButton);
            for (var i = 0; i < 200 && window.ResultsPage.Visibility != Visibility.Visible; i++) await Task.Delay(100);
            if (window.Filter.SelectedIndex != (int)Category.Issues) throw new Exception("Scans must open on Issues.");
            CheckBrowser(2);
            await Capture("results");
            await PreviewAsync(window.ResultFiles[0]);
            await Capture("preview");
            await PreviewAsync(window.ResultFiles[1], window.NextFileButton);
            await PreviewAsync(window.ResultFiles[0], window.PreviousFileButton);
            Click(window.BackToResults);
            CheckBrowser(2);
            await PreviewAsync(window.ResultFiles[1]);
            window.Filter.SelectedIndex = (int)Category.All;
            CheckBrowser(2);
            await PreviewAsync(window.ResultFiles[0]);
            window.Search.Text = "Copy";
            CheckBrowser(1);
            if (window.ResultFiles[0].File.Name != "Summer - Copy.jpg") throw new Exception("Search failed.");
            window.Search.Clear();
            window.Destination.Text = Path.Combine(work, "quarantine");
            Click(window.MovesTab);
            for (var i = 0; i < 60 && !window.ApplyButton.IsEnabled; i++) await Task.Delay(100);
            if (window.MoveGrid.Items.Count != 1) throw new Exception("Move preview failed. " + window.MoveIssues.Text);
            await Capture("moves");
            Click(window.SettingsButton);
            window.EngineChoice.SelectedIndex = 1;
            window.ManagedPanel.Storage.Text = Path.Combine(work, "models");
            window.ManagedPanel.Cpu.Text = "3";
            window.ManagedPanel.Model.Text = Path.Combine(work, "test.gguf");
            window.ManagedPanel.Projector.Text = Path.Combine(work, "mmproj-test.gguf");
            await Task.Delay(450);
            await Capture("settings");
            CheckLabel(window.ManagedPanel.Downloads);
            window.ManagedPanel.Downloads.IsChecked = true;
            CheckLabel(window.ManagedPanel.Experimental);
            window.ManagedPanel.Experimental.IsChecked = true;
            await Capture("downloads");
            if (!window.ManagedPanel.PrepareProfile.Content.ToString()!.Contains("Download") ||
                window.ManagedPanel.Automatic.IsChecked != false)
                throw new Exception("Manual model setup must be available without automatic downloads.");
            window.ManagedPanel.Downloads.IsChecked = false;
            Click(window.SaveButton);
            var prefs = store.LoadPreferences();
            if (!prefs.UseLlama || prefs.Managed.CpuThreads != 3 || prefs.Managed.ModelFile != Path.Combine(work, "test.gguf") ||
                prefs.Managed.ProjectorFile != Path.Combine(work, "mmproj-test.gguf"))
                throw new Exception("Settings did not retain model, projector, or performance choices.");
            for (var i = 0; i < 60 && !window.RescanButton.IsEnabled; i++) await Task.Delay(100);
            Click(window.RescanButton);
            if (window.Sources.Text != library || window.ScanName.Text != customName || window.UseVision.IsChecked != false)
                throw new Exception("Scan again must retain the custom name, source and options.");
            using (var dark = new MagickImage(MagickColors.Black, 640, 480))
                dark.Write(Path.Combine(library, "Night.jpg"));
            window.UseVision.IsChecked = true;
            Click(window.ScanButton);
            for (var i = 0; i < 100 && window.ResultsPage.Visibility != Visibility.Visible; i++) await Task.Delay(100);
            if (window.History.Items.Count != 2 || !store.History(out _).First().Vision ||
                window.ResultWarning.Visibility != Visibility.Visible || window.Filter.SelectedIndex != (int)Category.Issues)
                throw new Exception("Repeat scan with an unavailable model did not preserve history and results.");
            CheckBrowser(3);
            window.Filter.SelectedIndex = (int)Category.Junk;
            window.Threshold.Value = 96;
            window.Search.Text = "Night.jpg";
            Click(window.PickShown);
            await PreviewAsync(window.ResultFiles.Single());
            await Capture("junk");
            if (window.DetailPanel.DataContext is not ResultRow { Selected: true } ||
                !window.NotJunkButton.IsVisible || JunkCount() != 1)
                throw new Exception("A flagged photo should have a Not junk action.");
            Click(window.NotJunkButton);
            CheckBrowser(0);
            if (window.Filter.SelectedIndex != (int)Category.Junk ||
                window.Threshold.Value != 96 || window.Search.Text != "Night.jpg" ||
                JunkCount() != 0 || !window.SelectionCount.Text.StartsWith("1 selected"))
                throw new Exception("Not junk should remove the flag and its move pick without resetting the filters.");
            window.Filter.SelectedIndex = (int)Category.NotJunk;
            await PreviewAsync(window.ResultFiles.Single());
            await Capture("not-junk");
            if (window.DetailPanel.DataContext is not ResultRow { NotJunk: true, CanSelect: false } ||
                !window.NotJunkButton.IsVisible || window.PickShown.IsVisible)
                throw new Exception("Corrected photos must be available for undo and excluded from bulk moves.");
            Click(window.NotJunkButton);
            CheckBrowser(0);
            window.Filter.SelectedIndex = (int)Category.Junk;
            if (window.ResultFiles.Single() is not { Selected: false, NotJunk: false } ||
                JunkCount() != 1 ||
                store.Open(store.History(out _).First()).SelectedFiles().Any(f => f.Path.EndsWith("Night.jpg")))
                throw new Exception("Undo should restore findings without checking the move box.");
            var scan = store.History(out _).First();
            var report = store.Open(scan).Data;
            var summer = report.Files.Single(f => f.Name == "Summer.jpg");
            var night = report.Files.Single(f => f.Name == "Night.jpg");
            window.Search.Clear();
            window.Filter.SelectedIndex = (int)Category.All;
            await ClickTileAsync(night.Id, "TileNotJunk", "Not junk", 3);
            await ClickTileAsync(summer.Id, "TileProcessed", "Mark processed", 3);
            var saved = store.Open(scan);
            if (saved.WithState(ReviewState.NotJunk).Single() != night.Id || saved.WithState(ReviewState.Processed).Single() != summer.Id)
                throw new Exception("Tile decisions must persist on the clicked photos.");
            window.Filter.SelectedIndex = (int)Category.NotJunk;
            await ClickTileAsync(night.Id, "TileNotJunk", "Undo not junk", 0);
            window.Filter.SelectedIndex = (int)Category.Processed;
            await ClickTileAsync(summer.Id, "TileProcessed", "Reopen photo", 0);
            if (store.Open(scan).Decisions.Count != 0) throw new Exception("Gallery undo left a saved decision.");
            const string reason = "The scene is sideways. Rotate 90° clockwise.";
            var flagged = summer with { Review = new PhotoReview("Test model", true, reason) };
            report.Files[summer.Id] = flagged;
            var sample = scan with { Id = Guid.NewGuid().ToString("N"), Name = "Review", Warning = null, Started = DateTimeOffset.Now };
            store.Database.SaveRun(sample, report);
            await CheckStartupAsync();

            async Task CheckStartupAsync()
            {
                static void Toggle(CheckBox? box, bool value)
                {
                    if (box is not { IsVisible: true, IsEnabled: true, IsChecked: bool current } || current == value)
                        throw new Exception("The quarantine checkbox was unavailable or out of sync.");
                    box.SetCurrentValue(CheckBox.IsCheckedProperty, value);
                    box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }

                var reopened = CreateWindow();
                reopened.Show();
                try
                {
                    for (var i = 0; i < 60 && !reopened.ResultsPage.IsVisible; i++) await Task.Delay(100);
                    await reopened.Dispatcher.InvokeAsync(reopened.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    if (reopened.History.SelectedItem is not Run selected || selected.Id != sample.Id ||
                        reopened.TitleText.Text != sample.Name || !reopened.ResultsPage.IsVisible ||
                        reopened.ResultFiles.Single(r => r.File.Id == summer.Id).FlagReason != reason)
                        throw new Exception("Startup must select and display the latest active report.");

                    var row = reopened.ResultFiles.Single(r => r.File.Id == night.Id);
                    Toggle(FindTileControl<CheckBox>(reopened.GridResults, row, "Pick"), true);
                    if (!row.Selected || !store.Open(sample).Selection.Contains(night.Id) || store.Open(scan).Selection.Contains(night.Id))
                        throw new Exception("The gallery pick must be saved only on the selected scan.");
                    reopened.OpenPreview(row);
                    await reopened.Dispatcher.InvokeAsync(reopened.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    Toggle(reopened.PreviewPick, false);
                    if (row.Selected || store.Open(sample).Selection.Contains(night.Id))
                        throw new Exception("Clearing the preview pick must update the gallery and the saved selection.");
                }
                finally { reopened.Close(); }
            }

            Click(window.NewButton);
            window.Runs.Insert(0, sample);
            window.History.SelectedIndex = 0;
            for (var i = 0; i < 60 && !window.RunButtons.IsEnabled; i++) await Task.Delay(100);
            window.Filter.SelectedIndex = (int)Category.Model;
            await PreviewAsync(window.ResultFiles.Single());
            await Capture("flag-reason");
            if (!window.FlagPanel.IsVisible || window.FlagReason.Text != reason || !window.EditButton.IsVisible ||
                !window.ProcessButton.IsVisible || !window.CompleteButton.IsVisible || !window.DeleteButton.IsVisible)
                throw new Exception("Show the model's reason and review actions on flagged photos.");
            var editor = new PhotoEditor(flagged)
            {
                ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000
            };
            editor.Show();
            try
            {
                for (var i = 0; i < 60 && !editor.SaveButton.IsEnabled; i++) await Task.Delay(100);
                if (!editor.SaveButton.IsEnabled || editor.ReviewReason.Text != reason ||
                    editor.OutputFormat.SelectedItem is not PhotoFormat { Encoder: MagickFormat.Jpeg } ||
                    editor.ProcessOriginal.IsChecked != true)
                    throw new Exception("Editor must show the reason and offer to mark the original processed.");
                await Capture("editor", editor);
                var width = editor.Preview.Source.Width;
                Click(editor.RotateRightButton);
                for (var i = 0; i < 60 && !editor.SaveButton.IsEnabled; i++) await Task.Delay(100);
                if (!editor.SaveButton.IsEnabled || editor.Preview.Source.Height != width)
                    throw new Exception("Rotation must update the preview.");
            }
            finally { editor.Close(); }
            Click(window.ProcessButton);
            CheckBrowser(0);
            window.Filter.SelectedIndex = (int)Category.Processed;
            Click(window.CompleteButton);
            if (!store.History(out _).Single(r => r.Id == sample.Id).Completed ||
                window.History.Items.OfType<Run>().Any(r => r.Id == sample.Id) ||
                window.History.SelectedIndex != -1 || !window.SetupPage.IsVisible || window.ShowArchived.IsChecked != false ||
                window.DeleteButton.IsVisible)
                throw new Exception("Completing a scan must hide it and return to setup without opening a neighboring scan.");

            async Task OpenHistoryAsync(string id)
            {
                window.History.SelectedItem = window.History.Items.OfType<Run>().Single(r => r.Id == id);
                for (var i = 0; i < 60 && !window.RunButtons.IsEnabled; i++) await Task.Delay(100);
                if (!window.RunButtons.IsEnabled || !window.ResultsPage.IsVisible)
                    throw new Exception("The selected scan did not finish opening.");
            }

            // An older archived scan should appear above a newer, active scan.
            await OpenHistoryAsync(window.History.Items.OfType<Run>().Single(r => r.Id != scan.Id).Id);
            Click(window.CompleteButton);
            await OpenHistoryAsync(scan.Id);
            window.ShowArchived.IsChecked = true;
            if (!window.History.Items.OfType<Run>().Select(r => r.Completed).SequenceEqual([true, true, false]) ||
                window.History.SelectedItem is not Run selected || selected.Id != scan.Id || !window.ResultsPage.IsVisible)
                throw new Exception("Show archived must put completed scans first and retain the active review.");
            window.ShowArchived.IsChecked = false;
            if (window.History.Items.Count != 1 || window.History.SelectedIndex != 0)
                throw new Exception("Hiding archived scans must retain the selected active scan.");

            Click(window.CompleteButton);
            if (window.History.Items.Count != 0 || !window.NoHistory.IsVisible || !window.ShowArchived.IsVisible)
                throw new Exception("The archive must remain accessible after completing the last active scan.");
            window.ShowArchived.IsChecked = true;
            if (window.History.Items.Count != 3 || window.NoHistory.IsVisible || window.History.SelectedIndex != -1)
                throw new Exception("Show archived must repopulate empty history without opening a scan.");
            await OpenHistoryAsync(sample.Id);
            window.Filter.SelectedIndex = (int)Category.Processed;
            if (!window.DeleteButton.IsVisible || window.ResultFiles.Single() is not { Processed: true } processed ||
                processed.File.Id != summer.Id)
                throw new Exception("The archived scan lost the processed photo.");
            Click(window.CompleteButton);
            if (window.ShowArchived.IsChecked != false || window.History.Items.OfType<Run>().Any(r => r.Completed) ||
                window.History.SelectedItem is not Run current || current.Id != sample.Id || !window.ResultsPage.IsVisible ||
                window.Filter.SelectedIndex != (int)Category.Processed || !window.ResultFiles.Single().Processed)
                throw new Exception("Reopening must hide other archived scans and keep the current review selected.");
            await PreviewAsync(window.ResultFiles.Single());
            Click(window.ProcessButton);
            CheckBrowser(0);
            if (store.History(out _).Single(r => r.Id == sample.Id).Completed || !store.Open(sample).ModelFlags.Any())
                throw new Exception("Reopen the scan and return the photo to its review queue.");
            Click(window.NewButton);
            if (window.UseVision.IsChecked != false) throw new Exception("AI must be opt-in.");
            await CheckMaximizeAsync(window);
            window.Close();
        }
    }

    private static async Task CheckMaximizeAsync(MainWindow window)
    {
        // Exercise the real window on the primary monitor, where SystemParameters reports the work area.
        window.Opacity = 0;
        var work = SystemParameters.WorkArea;
        window.Left = work.Left;
        window.Top = work.Top;
        window.Width = Math.Min(window.Width, work.Width);
        window.Height = Math.Min(window.Height, work.Height);
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        var normal = window.RenderSize;
        window.WindowState = WindowState.Maximized;
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        var shell = window.Shell;
        var bounds = new Rect(shell.PointToScreen(new Point()),
            shell.PointToScreen(new Point(shell.ActualWidth, shell.ActualHeight)));
        work.Transform(PresentationSource.FromVisual(window)!.CompositionTarget.TransformToDevice);
        // Allow a pixel of rounding at fractional display scales.
        if (Math.Abs(bounds.Left - work.Left) > 1 || Math.Abs(bounds.Top - work.Top) > 1 ||
            Math.Abs(bounds.Right - work.Right) > 1 || Math.Abs(bounds.Bottom - work.Bottom) > 1)
            throw new Exception($"Maximized content {bounds} did not fit the desktop work area {work}.");
        window.WindowState = WindowState.Normal;
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        if (window.RenderSize != normal)
            throw new Exception($"Restore changed the window size from {normal} to {window.RenderSize}.");
    }
}
