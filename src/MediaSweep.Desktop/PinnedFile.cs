using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace MediaSweep.Desktop;

/// <summary>Assets have fixed HTTPS sources, byte counts and SHA-256 digests. Never replace an existing file.</summary>
internal sealed record PinnedFile(string FileName, long Bytes, string Sha256, string BaseUrl, bool Experimental = false)
{
    public async Task<FileStream> OpenAsync(string directory, ManagedOptions options, HttpClient http,
        IProgress<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FileName.Length == 0 || FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            FileName.EndsWith('.') || FileName.EndsWith(' ') || Bytes < 1 || Sha256.Length != 64 || !Sha256.All(Uri.IsHexDigit) ||
            !Uri.TryCreate(BaseUrl + FileName, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Invalid download manifest.");

        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            if (!options.AllowDownloads)
                throw new InvalidOperationException($"Missing {FileName}. Prepare it in Settings or enable automatic downloads.");
            if (Experimental && !options.AllowExperimental)
                throw new InvalidOperationException("Enable experimental model downloads to install SmolVLM.");

            Directory.CreateDirectory(directory);
            var root = Path.GetPathRoot(Path.GetFullPath(path))!;
            if (!root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace < Bytes + (1L << 30))
                throw new IOException("Not enough space for this download plus 1 GB of working space.");
            await DownloadAsync(http, url, path, progress, ct);
        }

        // Keep the verified handle open for extraction, so replacing the ZIP cannot substitute an unchecked runtime.
        progress.Report($"Verifying {FileName}…");
        var file = File.OpenRead(path);
        try
        {
            if (file.Length != Bytes || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) != Sha256)
                throw new IOException($"Verification failed for {path}. Choose another folder to preserve this file.");
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private async Task DownloadAsync(HttpClient http, Uri url, string path, IProgress<string> progress, CancellationToken ct)
    {
        progress.Report($"Downloading {FileName}…");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new IOException("Insecure download redirect.");
        if (response.Content.Headers.ContentLength is long length && length != Bytes)
            throw new IOException("The download size differs from the pinned version.");

        var part = path + $".{Guid.NewGuid():N}.part";
        try
        {
            using var input = await response.Content.ReadAsStreamAsync(ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var buffer = new byte[1024 * 1024];
            long total = 0;
            var timer = Stopwatch.StartNew();
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true))
            {
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromMinutes(2));
                    int read = await input.ReadAsync(buffer, idle.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > Bytes) throw new IOException("Download exceeds the pinned file size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    if (timer.ElapsedMilliseconds < 400) continue;
                    progress.Report($"Downloading {FileName} · {total / 1e6:F1} / {Bytes / 1e6:F1} MB");
                    timer.Restart();
                }
            }
            if (total != Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != Sha256)
                throw new IOException($"Checksum mismatch for {FileName}. Installation stopped.");
            ct.ThrowIfCancellationRequested();
            File.Move(part, path);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The download stalled. Try {FileName} again.");
        }
        finally
        {
            if (File.Exists(part)) File.Delete(part);
        }
    }
}
