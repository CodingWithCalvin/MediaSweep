using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace MediaSweep.Desktop.Tests;

internal static class DownloadTests
{
    public static async Task RunAsync(string work)
    {
        var options = new ManagedOptions { ModelDirectory = work };
        var progress = new Progress<string>();
        var ct = CancellationToken.None;
        var cpu = ManagedDownloads.Installation(options);
        var gpu = ManagedDownloads.Installation(options with { GpuLayers = 1 });
        Check(cpu.Status.Contains("CPU") && gpu.Status.Contains("Vulkan") && cpu.InstalledPath == "", "Runtime selection");
        Check(!options.AllowDownloads && !options.AllowExperimental && !options.AutoDownloadMissing, "Offline defaults");

        var fixture = new FakeDownload();
        using var http = new HttpClient(fixture);
        var asset = new PinnedFile("test.gguf", fixture.Data.Length,
            Convert.ToHexStringLower(SHA256.HashData(fixture.Data)), "https://example.invalid/", Experimental: true);
        var enabled = options with { AllowDownloads = true, AllowExperimental = true };
        async Task Open(PinnedFile file, ManagedOptions settings)
        {
            using var stream = await file.OpenAsync(work, settings, http, progress, ct);
            Check(stream.Position == 0 && stream.Length == file.Bytes, "Expected a verified stream");
        }

        await Reject<InvalidOperationException>(() => Open(asset, options));
        await Reject<InvalidOperationException>(() => Open(asset, enabled with { AllowExperimental = false }));
        await Reject<InvalidDataException>(() => Open(asset with { BaseUrl = "http://example.invalid/" }, enabled));
        await Reject<InvalidDataException>(() => Open(asset with { FileName = "../outside" }, enabled));
        Check(fixture.Requests == 0, "Invalid setup reached the network");

        await Reject<IOException>(() => Open(asset with { Bytes = 1 }, enabled));
        await Reject<IOException>(() => Open(asset with { Sha256 = new string('0', 64) }, enabled));
        Check(!Directory.EnumerateFileSystemEntries(work).Any(), "Failed download left partial files");
        await Open(asset, enabled);
        var requests = fixture.Requests;
        await Open(asset, options);
        var file = Path.Combine(work, asset.FileName);
        File.WriteAllBytes(file, new byte[fixture.Data.Length]);
        await Reject<IOException>(() => Open(asset, enabled));
        Check(fixture.Requests == requests && File.ReadAllBytes(file).All(b => b == 0), "Existing files must be preserved");

        var target = Path.Combine(work, "runtime");
        async Task<string> Install(string[] names, CancellationToken token = default)
        {
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var name in names)
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.Write(fixture.Data);
                }
            archive.Position = 0;
            return await ManagedDownloads.InstallAsync(archive, target, progress, token);
        }

        const string server = "llama-server.exe";
        await Reject<InvalidDataException>(() => Install(["library.dll"]));
        foreach (var bad in new[] { "../outside", "folder/../escape", "C:/outside", "file:stream", "LLAMA-SERVER.EXE" })
            await Reject<InvalidDataException>(() => Install([server, bad]));
        string[] valid = [server, "library.dll", "licenses/notice.txt"];
        await Reject<OperationCanceledException>(() => Install(valid, new CancellationToken(true)));
        Check(!Directory.EnumerateDirectories(work).Any(), "Failed runtime install left staging files");
        var exe = await Install(valid);
        Check(File.Exists(exe) && await Install(valid) == exe, "Offline runtime reuse");
        File.WriteAllBytes(Path.Combine(target, "library.dll"), new byte[fixture.Data.Length]);
        await Reject<IOException>(() => Install(valid));
    }

    private sealed class FakeDownload : HttpMessageHandler
    {
        public readonly byte[] Data = "fixture"u8.ToArray();
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request, Content = new ByteArrayContent(Data) });
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
