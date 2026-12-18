using System.IO;
using System.Windows;

namespace MediaSweep.Desktop;

public partial class App : Application
{
    private FileStream? _session;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Application.Run(window) can supply an already configured workspace.
        if (MainWindow is not null) return;
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaSweep");
            Directory.CreateDirectory(root);
            _session = File.Open(Path.Combine(root, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            MainWindow = new MainWindow(new ScanStore(root));
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            var message = _session is null ? "Could not start MediaSweep. Check whether it is already open."
                : "Could not load the MediaSweep workspace.";
            MessageBox.Show(message + "\n\n" + ex.GetBaseException().Message,
                "MediaSweep", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _session?.Dispose();
        base.OnExit(e);
    }
}
