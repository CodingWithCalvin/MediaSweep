using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MediaSweep.Desktop;

internal sealed record ManagedOptions
{
    public string ModelDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaSweep", "models");
    public string ModelFile { get; init; } = "";
    public string ProjectorFile { get; init; } = "";
    public int GpuLayers { get; init; }
    public int CpuThreads { get; init; } = Math.Clamp(Environment.ProcessorCount, 1, 8);
    public int PromptThreads { get; init; }
    public int ContextSize { get; init; } = 4096;
    public int Port { get; init; } = 18765;
    public int TimeoutSeconds { get; init; } = 180;
    public bool AllowDownloads { get; init; }
    public bool AllowExperimental { get; init; }
    public bool AutoDownloadMissing { get; init; }
    public bool UseExisting { get; init; }
}

/// <summary>Scout's managed runtime with a small vision profile. Both GGUFs come from one pinned revision.</summary>
internal static class ManagedDownloads
{
    private const string ModelUrl = "https://huggingface.co/ggml-org/SmolVLM-500M-Instruct-GGUF/resolve/72e986006ef53e37cdd3f6d4241c90b0f01df376/";
    private const string RuntimeUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b11908/";
    private const string Server = "llama-server.exe";
    private static readonly PinnedFile Model = new("SmolVLM-500M-Instruct-Q8_0.gguf", 436806912,
        "9d4612de6a42214499e301494a3ecc2be0abdd9de44e663bda63f1152fad1bf4", ModelUrl, Experimental: true);
    private static readonly PinnedFile Projector = new("mmproj-SmolVLM-500M-Instruct-Q8_0.gguf", 108783360,
        "d1eb8b6b23979205fdf63703ed10f788131a3f812c7b1f72e0119d5d81295150", ModelUrl, Experimental: true);
    private static readonly PinnedFile Cpu = new("llama-b11908-bin-win-cpu-x64.zip", 24218739,
        "4f16d1da0b6d58d258002f10f25b79d484b776078f172a569453b73a068f0ed5", RuntimeUrl);
    private static readonly PinnedFile Vulkan = new("llama-b11908-bin-win-vulkan-x64.zip", 37141630,
        "22f3aa96bb5479be470efb03b370fa203b638bfecec19dacdca402fdd3c7381c", RuntimeUrl);
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false });

    public static string ProfileName => "SmolVLM 500M Instruct Q8_0 + projector · 546 MB · experimental";

    private static (PinnedFile File, string Folder, string Name) Runtime(ManagedOptions options) =>
        options.GpuLayers > 0 ? (Vulkan, "b11908-vulkan", "llama.cpp b11908 Vulkan") :
                               (Cpu, "b11908-cpu", "llama.cpp b11908 CPU");

    public static (string Status, string InstalledPath) Installation(ManagedOptions options)
    {
        var (file, folder, name) = Runtime(options);
        if (!Path.IsPathFullyQualified(options.ModelDirectory)) return ("Choose a model directory", "");
        var root = Path.Combine(options.ModelDirectory, "runtimes");
        var exe = Path.Combine(root, folder, Server);
        if (!File.Exists(exe)) return ($"Not installed · {name}", "");
        return File.Exists(Path.Combine(root, file.FileName))
            ? ($"Installed · {name} · verified before each use", exe)
            : ($"Incomplete · {name} · download the archive again", exe);
    }

    // Running a scan is never implicit consent to download. Previously verified installs also work offline.
    public static Task<(string Exe, string Model, string Projector)> EnsureAsync(
        ManagedOptions options, IProgress<string> progress, CancellationToken ct) =>
        PrepareAsync(options with { AllowDownloads = options.AllowDownloads && options.AutoDownloadMissing }, progress, ct);

    public static Task<(string Exe, string Model, string Projector)> DownloadAsync(
        ManagedOptions options, IProgress<string> progress, CancellationToken ct) =>
        PrepareAsync(options with { ModelFile = "", ProjectorFile = "" }, progress, ct);

    private static async Task<(string Exe, string Model, string Projector)> PrepareAsync(
        ManagedOptions options, IProgress<string> progress, CancellationToken ct)
    {
        var root = ModelRoot(options);
        if (string.IsNullOrWhiteSpace(options.ModelFile) != string.IsNullOrWhiteSpace(options.ProjectorFile))
            throw new ArgumentException("Select both a model and its matching vision projector, or leave both empty.");

        async Task<string> ResolveAsync(string selected, PinnedFile profile)
        {
            ct.ThrowIfCancellationRequested();
            var pinned = Path.Combine(root, profile.FileName);
            if (string.IsNullOrWhiteSpace(selected)) selected = pinned;
            if (!Path.IsPathFullyQualified(selected) || !selected.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a fully qualified GGUF file path.");
            if (string.Equals(Path.GetFullPath(selected), pinned, StringComparison.OrdinalIgnoreCase))
            {
                using var verified = await profile.OpenAsync(root, options, Http, progress, ct);
                return verified.Name;
            }

            using var file = File.OpenRead(selected);
            using var reader = new BinaryReader(file);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual("GGUF"u8))
                throw new InvalidDataException($"Invalid GGUF file. Check {selected}.");
            return file.Name;
        }

        var model = await ResolveAsync(options.ModelFile, Model);
        var projector = await ResolveAsync(options.ProjectorFile, Projector);
        if (string.Equals(model, projector, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The model and vision projector must be separate files.");
        return (await RuntimeAsync(options, progress, ct), model, projector);
    }

    private static string ModelRoot(ManagedOptions options)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The managed runtime requires Windows x64.");
        if (!Path.IsPathFullyQualified(options.ModelDirectory))
            throw new ArgumentException("Choose a fully qualified model directory.");
        return Path.GetFullPath(options.ModelDirectory);
    }

    public static async Task<string> RuntimeAsync(ManagedOptions options, IProgress<string> progress, CancellationToken ct)
    {
        var (file, folder, _) = Runtime(options);
        var root = Path.Combine(ModelRoot(options), "runtimes");
        using var verified = await file.OpenAsync(root, options, Http, progress, ct);
        return await InstallAsync(verified, Path.Combine(root, folder), progress, ct);
    }

    internal static async Task<string> InstallAsync(Stream verifiedArchive, string target, IProgress<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var zip = new ZipArchive(verifiedArchive, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is 0 or > 500 || zip.Entries.Sum(e => e.Length) > (1L << 30))
            throw new InvalidDataException("Unexpected runtime archive size.");

        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var parts = Path.TrimEndingDirectorySeparator(path).Split(Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(path) || parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unsafe runtime archive path.");
            if (entry.Name.Length > 0 && !files.TryAdd(path, entry))
                throw new InvalidDataException("Duplicate runtime archive path.");
        }
        if (!files.ContainsKey(Server)) throw new InvalidDataException("No llama-server executable in the runtime archive.");

        var executable = Path.Combine(target, Server);
        if (Directory.Exists(target))
        {
            progress.Report("Verifying installed llama-server and libraries…");
            await VerifyRuntimeAsync(new DirectoryInfo(target), target, files, ct);
            if (files.Count != 0) throw new IOException("Managed runtime is incomplete. Choose a new model directory.");
            return executable;
        }

        var staging = target + $".{Guid.NewGuid():N}.partial";
        Directory.CreateDirectory(staging);
        try
        {
            progress.Report("Installing verified llama-server and libraries…");
            foreach (var (name, entry) in files)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(staging, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                await input.CopyToAsync(output, ct);
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
            return executable;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    // Compare the entire executable directory with the pinned archive, including unexpected DLLs.
    private static async Task VerifyRuntimeAsync(DirectoryInfo directory, string root,
        Dictionary<string, ZipArchiveEntry> remaining, CancellationToken ct)
    {
        if (directory.LinkTarget is not null) throw new IOException("Linked runtime directory.");
        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (item is DirectoryInfo sub)
            {
                await VerifyRuntimeAsync(sub, root, remaining, ct);
                continue;
            }
            if (item.LinkTarget is not null || !remaining.Remove(Path.GetRelativePath(root, item.FullName), out var entry))
                throw new IOException($"Unexpected file in managed runtime. Check {item.FullName}.");
            using var actual = File.OpenRead(item.FullName);
            using var expected = entry.Open();
            var expectedHash = await SHA256.HashDataAsync(expected, ct);
            if (actual.Length != entry.Length || !CryptographicOperations.FixedTimeEquals(
                    await SHA256.HashDataAsync(actual, ct), expectedHash))
                throw new IOException($"Managed runtime verification failed for {item.FullName}.");
        }
    }
}
