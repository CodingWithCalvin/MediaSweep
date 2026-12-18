using System.IO;
using ImageMagick;

namespace MediaSweep.Desktop.Tests;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var work = Directory.CreateTempSubdirectory("mediasweep-tests-");
        string Folder(string name) => work.CreateSubdirectory(name).FullName;
        try
        {
            MoveTests.Run(Folder("moves"));
            PhotoEditTests.Run(Folder("edits"));
            VisionTests.RunAsync().GetAwaiter().GetResult();
            DownloadTests.RunAsync(Folder("downloads")).GetAwaiter().GetResult();
            StorageTests.RunAsync(Folder("storage")).GetAwaiter().GetResult();
            WorkflowTests.RunAsync(Folder("workflow")).GetAwaiter().GetResult();
            if (args.Length == 2 && args[0] == "--screenshots") WindowTests.Run(Folder("ui"), args[1]);
            if (args.Length == 2 && args[0] is "--live-model" or "--offline-model")
                TestModelAsync(args[1], Folder("live"), args[0] == "--live-model").GetAwaiter().GetResult();
            Console.WriteLine("Desktop tests passed.");
        }
        finally { work.Delete(recursive: true); }
    }

    // Opt-in integration check. Only the test image below is sent to the managed loopback server.
    private static async Task TestModelAsync(string folder, string work, bool download)
    {
        var options = new ManagedOptions
        {
            ModelDirectory = Path.GetFullPath(folder),
            AllowDownloads = download, AllowExperimental = download, AutoDownloadMissing = download
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var root = Directory.CreateDirectory(Path.Combine(work, "photos")).FullName;
        using var photo = new MagickImage(MagickColors.DarkGray, 320, 240);
        photo.Write(Path.Combine(root, "test.jpg"));
        var store = new ScanStore(Path.Combine(work, "history"));
        using var vision = new LocalVision();
        var run = new Run(Guid.NewGuid().ToString("N"), "Local test", [root], false, false, true,
            new Preferences { UseLlama = true, Managed = options }, DateTimeOffset.Now);
        await store.ScanAsync(run, vision, p => Console.WriteLine(p.Stage), stop.Token);
        if (!run.Ready || run.Warning is not null || store.Open(run).Data.Files.Single().Review is not { } answer)
            throw new InvalidOperationException(string.Join(Environment.NewLine, run.Activity));
        Console.WriteLine($"Local model responded with flagged={answer.Flagged} and a {answer.Reason.Length}-character explanation.");
    }
}
