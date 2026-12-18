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
            var store = new ScanStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaSweep"));
            Directory.CreateDirectory(store.Root);
            _session = File.Open(Path.Combine(store.Root, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            MainWindow = new MainWindow(store);
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not start MediaSweep. Check whether it is already open.\n\n" + ex.GetBaseException().Message,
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
