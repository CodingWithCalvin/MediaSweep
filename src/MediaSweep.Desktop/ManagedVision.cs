using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace MediaSweep.Desktop;

/// <summary>A single llama.cpp vision session, either owned by this scan or supplied by the user.</summary>
internal sealed class ManagedVision : IAsyncDisposable
{
    private const string Alias = "mediasweep";
    private readonly HttpClient _http;
    private readonly int _timeoutSeconds;
    private string _model = Alias;
    private Process? _process;
    public string? CacheScope { get; private set; }

    private ManagedVision(int timeoutSeconds, HttpMessageHandler? handler)
    {
        _timeoutSeconds = timeoutSeconds;
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
        })
        {
            // Loading the model and reviewing a single photo have separate time budgets.
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }

    public static async Task<ManagedVision> StartAsync(ManagedOptions options, IProgress<string> progress,
        CancellationToken ct, HttpMessageHandler? handler = null)
    {
        ct.ThrowIfCancellationRequested();
        if (options.TimeoutSeconds is < 1 or > 3600)
            throw new ArgumentException("Choose a request timeout between 1 and 3600 seconds.");
        if (options.UseExisting && options.Port is < 1 or > 65535)
            throw new ArgumentException("Choose a local port between 1 and 65535.");
        if (!options.UseExisting && (options.GpuLayers is < 0 or > 1024 || options.CpuThreads is < 1 or > 1024 ||
            options.PromptThreads is < 0 or > 1024 || options.ContextSize is < 1024 or > 131072))
            throw new ArgumentException("Check the GPU layers, CPU threads, prompt threads and context size.");

        var session = new ManagedVision(options.TimeoutSeconds, handler);
        try
        {
            int port = options.Port;
            if (!options.UseExisting)
            {
                var files = await ManagedDownloads.EnsureAsync(options, progress, ct);
                static string Stamp(string file) => $"{file}/{new FileInfo(file).Length}/{File.GetLastWriteTimeUtc(file).Ticks}";
                session.CacheScope = $"llama/{Stamp(files.Model)}/{Stamp(files.Projector)}";
                ct.ThrowIfCancellationRequested();
                progress.Report("Loading the local model and vision projector…");
                port = FreePort();
                var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                session._http.DefaultRequestHeaders.Authorization = new("Bearer", key);
                session._process = Process.Start(LaunchOptions(options, files, port, key))
                    ?? throw new IOException("Could not launch llama-server.");
                session._process.BeginOutputReadLine();
                session._process.BeginErrorReadLine();
            }
            else progress.Report($"Checking llama.cpp on port {port}…");

            session._http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            await session.WaitForVisionAsync(ct);
            progress.Report("Local vision model ready.");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static ProcessStartInfo LaunchOptions(ManagedOptions options,
        (string Exe, string Model, string Projector) files, int port, string key)
    {
        var start = new ProcessStartInfo(files.Exe)
        {
            WorkingDirectory = Path.GetDirectoryName(files.Exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Keep ambient server options (e.g. tunnels, tools or model URLs) out of this offline session.
        foreach (var name in start.Environment.Keys.Where(n => n.StartsWith("LLAMA_ARG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["LLAMA_API_KEY"] = key;
        int promptThreads = options.PromptThreads == 0 ? options.CpuThreads : options.PromptThreads;
        string[] args =
        [
            "-m", files.Model, "--mmproj", files.Projector, "--alias", Alias,
            "--host", "127.0.0.1", "--port", port.ToString(), "--offline", "--no-webui",
            "-np", "1", "-c", options.ContextSize.ToString(), "-ngl", options.GpuLayers.ToString(),
            "-t", options.CpuThreads.ToString(), "-tb", promptThreads.ToString(), "--reasoning", "off",
        ];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (options.GpuLayers == 0) start.ArgumentList.Add("--no-mmproj-offload");
        return start;
    }

    private void CheckProcess()
    {
        if (_process is { HasExited: true })
            throw new IOException("llama-server exited. Check that the model and projector match and that enough RAM or GPU memory is available.");
    }

    private async Task WaitForVisionAsync(CancellationToken ct)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(_process is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(10));
        try
        {
            while (true)
            {
                startup.Token.ThrowIfCancellationRequested();
                CheckProcess();
                try
                {
                    using var response = await _http.GetAsync("health", startup.Token);
                    if (response.IsSuccessStatusCode) break;
                    if (response.StatusCode != HttpStatusCode.ServiceUnavailable) response.EnsureSuccessStatusCode();
                }
                catch (HttpRequestException e) when (_process is not null && e.HttpRequestError == HttpRequestError.ConnectionError)
                {
                    // The managed server may still be binding its socket.
                }
                await Task.Delay(500, startup.Token);
            }

            using var props = await _http.GetAsync("props", startup.Token);
            props.EnsureSuccessStatusCode();
            var details = await props.Content.ReadFromJsonAsync<ServerDetails>(startup.Token);
            CheckProcess();
            if (details?.Modalities?.Vision != true)
                throw new InvalidDataException("llama.cpp has no vision support. Load a vision model with its matching --mmproj file.");
            if (_process is null && !string.IsNullOrWhiteSpace(details.ModelAlias)) _model = details.ModelAlias;
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The local model did not become ready in time. Check the model and available memory.", e);
        }
        catch (HttpRequestException e) when (_process is null)
        {
            throw new IOException($"Cannot reach llama.cpp on port {_http.BaseAddress!.Port}. Start a local vision server or choose managed setup.", e);
        }
    }

    public async Task<VisionFinding> InspectAsync(byte[] jpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckProcess();
        object[] content =
        [
            new { type = "text", text = VisionFinding.Prompt },
            new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } },
        ];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));

        async Task<Choice> RequestAsync(int maxTokens)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var request = new
            {
                model = _model,
                messages = new[] { new { role = "user", content } },
                stream = false,
                temperature = 0,
                seed = 42,
                max_tokens = maxTokens,
                chat_template_kwargs = new { enable_thinking = false },
                response_format = new
                {
                    type = "json_schema",
                    json_schema = new { name = "photo_review", strict = true, schema = VisionFinding.Schema },
                },
            };
            using var response = await _http.PostAsJsonAsync("v1/chat/completions", request, timeout.Token);
            response.EnsureSuccessStatusCode();
            var completion = await response.Content.ReadFromJsonAsync<Completion>(timeout.Token);
            if (completion?.Choices is not [{ } choice])
                throw new InvalidDataException("llama.cpp did not return a single photo review.");
            if (choice.FinishReason == "content_filter" || !string.IsNullOrEmpty(choice.Message?.Refusal))
                throw new InvalidDataException("llama.cpp declined to review this photo.");
            return choice;
        }

        try
        {
            // Both attempts share the photo's timeout. Never parse or cache a truncated answer.
            const int maxTokens = 160;
            var choice = await RequestAsync(maxTokens);
            if (choice.FinishReason == "length") choice = await RequestAsync(maxTokens * 2);
            if (choice.FinishReason == "length")
                throw new InvalidDataException($"llama.cpp reported a length limit even after retrying with {maxTokens * 2} tokens.");
            if (choice.FinishReason != "stop")
                throw new InvalidDataException("llama.cpp ended the review without signaling completion.");
            if (choice.Message?.Content is not { } answer || string.IsNullOrWhiteSpace(answer))
                throw new InvalidDataException("llama.cpp returned an empty photo review.");
            return VisionFinding.Parse(answer);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Photo review exceeded {_timeoutSeconds:N0} seconds. Increase the request timeout or try a smaller model.", e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        using var process = _process;
        _process = null;
        if (process is null || process.HasExited) return;
        try
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException) when (process.HasExited) { }
    }

    private sealed record ServerDetails(Modalities? Modalities, [property: JsonPropertyName("model_alias")] string? ModelAlias);
    private sealed record Modalities(bool Vision);
    private sealed record Completion(Choice[]? Choices);
    private sealed record Choice([property: JsonPropertyName("finish_reason")] string FinishReason, Message? Message);
    private sealed record Message(string? Content, string? Refusal);
}
