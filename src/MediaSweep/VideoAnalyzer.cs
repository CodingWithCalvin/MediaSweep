using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MediaSweep;

/// <summary>Samples frames from videos with ffmpeg and measures them like photos.</summary>
public sealed class VideoAnalyzer
{
    private static readonly double[] SamplePoints = [0.08, 0.25, 0.42, 0.58, 0.75, 0.92];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly string _ffmpeg;
    private readonly string _ffprobe;

    private VideoAnalyzer(string ffmpeg, string ffprobe)
    {
        _ffmpeg = ffmpeg;
        _ffprobe = ffprobe;
    }

    public static VideoAnalyzer? TryCreate(string? ffmpegOverride)
    {
        string? ffmpeg = ffmpegOverride is not null ? Path.GetFullPath(ffmpegOverride) : FindOnPath("ffmpeg");
        if (ffmpeg is null || !File.Exists(ffmpeg)) return null;

        var dir = Path.GetDirectoryName(ffmpeg)!;
        var probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var ffprobe = Path.Combine(dir, probeName);
        if (!File.Exists(ffprobe)) ffprobe = FindOnPath("ffprobe") ?? "";
        return File.Exists(ffprobe) ? new VideoAnalyzer(ffmpeg, ffprobe) : null;
    }

    public async Task AnalyzeAsync(MediaInfo m, CancellationToken ct)
    {
        var probe = await ProbeAsync(m.Path, ct);
        m.DurationSec = probe.Duration;
        m.Width = probe.Width;
        m.Height = probe.Height;
        m.TakenAt = probe.CreatedAt;

        var times = probe.Duration < 1.0
            ? [Math.Max(0, probe.Duration / 2)]
            : SamplePoints.Select(p => p * probe.Duration).ToArray();

        var frames = new List<FrameQuality>();
        var hashes = new List<ulong>();
        byte[]? sig = null;
        foreach (var t in times)
        {
            var frame = await ExtractFrameAsync(m.Path, t, ImageAnalyzer.WorkSize, ct);
            if (frame is null) continue;

            var q = ImageMetrics.Analyze(frame.Value.Rgb, frame.Value.W, frame.Value.H, out var hash, out var s);
            frames.Add(q);
            hashes.Add(hash);
            if (frames.Count == (times.Length + 1) / 2 || sig is null) sig = s;
        }

        if (frames.Count == 0)
        {
            throw new InvalidDataException("ffmpeg could not decode any frames.");
        }

        m.Frames = [.. frames];
        m.FrameHashes = [.. hashes];
        m.ColorSig = sig;
        m.Analyzed = true;
        m.Error = null;
    }

    public async Task WriteThumbnailAsync(string source, double duration, string target, int size, CancellationToken ct)
    {
        var t = duration > 2 ? duration * 0.25 : duration / 2;
        await RunAsync(_ffmpeg,
        [
            "-v", "error", "-nostdin", "-y",
            "-ss", t.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", source,
            "-frames:v", "1", "-an", "-sn",
            "-vf", $"scale={size}:{size}:force_original_aspect_ratio=decrease",
            "-q:v", "5",
            target,
        ], ct);
    }

    private async Task<(byte[] Rgb, int W, int H)?> ExtractFrameAsync(string path, double t, int size, CancellationToken ct)
    {
        byte[] ppm;
        try
        {
            ppm = await RunAsync(_ffmpeg,
            [
                "-v", "error", "-nostdin",
                "-ss", t.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", path,
                "-frames:v", "1", "-an", "-sn",
                "-vf", $"scale={size}:{size}:force_original_aspect_ratio=decrease",
                "-f", "image2pipe", "-vcodec", "ppm", "-",
            ], ct);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return ParsePpm(ppm);
    }

    private async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct)
    {
        var json = await RunAsync(_ffprobe,
        [
            "-v", "error", "-print_format", "json",
            "-show_format", "-show_streams", "-select_streams", "v:0",
            path,
        ], ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        double duration = 0;
        DateTime? created = null;
        if (root.TryGetProperty("format", out var format))
        {
            if (format.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), CultureInfo.InvariantCulture, out var dur))
            {
                duration = dur;
            }

            if (format.TryGetProperty("tags", out var tags) && tags.TryGetProperty("creation_time", out var ctime) &&
                DateTime.TryParse(ctime.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt) &&
                dt.Year > 1971)
            {
                created = dt.ToLocalTime();
            }
        }

        int w = 0, h = 0;
        if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
        {
            var s = streams[0];
            if (s.TryGetProperty("width", out var wp)) w = wp.GetInt32();
            if (s.TryGetProperty("height", out var hp)) h = hp.GetInt32();
            if (IsRotated90(s)) (w, h) = (h, w);
            if (duration <= 0 && s.TryGetProperty("duration", out var sd) &&
                double.TryParse(sd.GetString(), CultureInfo.InvariantCulture, out var sdur))
            {
                duration = sdur;
            }
        }

        if (w == 0 || h == 0)
        {
            throw new InvalidDataException("No video stream found.");
        }

        return new ProbeResult(duration, w, h, created);
    }

    private static bool IsRotated90(JsonElement stream)
    {
        double rotation = 0;
        if (stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var r) &&
            double.TryParse(r.GetString(), CultureInfo.InvariantCulture, out var rot))
        {
            rotation = rot;
        }

        if (stream.TryGetProperty("side_data_list", out var sdl))
        {
            foreach (var sd in sdl.EnumerateArray())
            {
                if (sd.TryGetProperty("rotation", out var rv) && rv.ValueKind == JsonValueKind.Number)
                {
                    rotation = rv.GetDouble();
                }
            }
        }

        return Math.Abs(Math.Round(rotation)) % 180 == 90;
    }

    private static (byte[] Rgb, int W, int H)? ParsePpm(byte[] data)
    {
        // Binary PPM: "P6" <ws> width <ws> height <ws> maxval <single ws> pixels
        int pos = 0;
        string? Token()
        {
            while (pos < data.Length)
            {
                if (data[pos] == '#')
                {
                    while (pos < data.Length && data[pos] != '\n') pos++;
                }
                else if (char.IsWhiteSpace((char)data[pos]))
                {
                    pos++;
                }
                else
                {
                    break;
                }
            }

            int start = pos;
            while (pos < data.Length && !char.IsWhiteSpace((char)data[pos])) pos++;
            return pos > start ? Encoding.ASCII.GetString(data, start, pos - start) : null;
        }

        if (Token() != "P6") return null;
        if (!int.TryParse(Token(), out var w) || !int.TryParse(Token(), out var h) || !int.TryParse(Token(), out var max)) return null;
        if (max != 255) return null;
        pos++; // single whitespace after maxval
        int len = w * h * 3;
        if (data.Length - pos < len) return null;
        return (data.AsSpan(pos, len).ToArray(), w, h);
    }

    private static async Task<byte[]> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
        using var ms = new MemoryStream();
        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(ms, timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"{Path.GetFileName(exe)} timed out");
        }

        if (proc.ExitCode != 0)
        {
            var err = (await stderr).Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(err) ? $"{Path.GetFileName(exe)} exited with {proc.ExitCode}" : err.Split('\n')[^1]);
        }

        return ms.ToArray();
    }

    private static string? FindOnPath(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }

        return null;
    }

    private sealed record ProbeResult(double Duration, int Width, int Height, DateTime? CreatedAt);
}
