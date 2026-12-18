using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MediaSweep.Desktop.Tests;

internal static class VisionTests
{
    public static async Task RunAsync()
    {
        await TestLlamaAsync();
        var ollama = new FakeOllama();
        using var vision = new LocalVision(ollama);
        const string model = LocalVision.DefaultModel;
        byte[] image = [1, 2, 3];
        var ct = CancellationToken.None;

        Check((await vision.ModelsAsync(false, ct)).Count == 0 && ollama.Pulls == 0, "Discovery must skip cloud and text-only models.");
        await vision.PrepareAsync(ollama, ct);
        Check(ollama.ProgressSeen && (await vision.ModelsAsync(false, ct)).Single() == model, "Missing download progress or model.");
        await vision.PrepareAsync(ollama, ct);
        Check(ollama.Pulls == 1, "Preparing an installed model triggered a second download.");

        var review = await vision.InspectAsync(model, image, ct);
        Check(review == new VisionFinding(true, "Finger blocking the lens."), "Incorrect model review.");
        ollama.CloudAlias = true;
        await ExpectAsync<InvalidOperationException>(() => vision.InspectAsync(model, image, ct));
        await ExpectAsync<InvalidOperationException>(() => vision.InspectAsync("vision:cloud", image, ct));
        Check(ollama.Chats == 1, "Photo sent to a cloud model.");

        ollama.CloudAlias = false;
        ollama.Answer = """{"reason":"Missing the decision."}""";
        await ExpectAsync<JsonException>(() => vision.InspectAsync(model, image, ct));
        ollama.Answer = """{"flagged":true,"reason":""}""";
        await ExpectAsync<InvalidDataException>(() => vision.InspectAsync(model, image, ct));
        using var cancel = new CancellationTokenSource();
        ollama.CancelOnChat = cancel;
        await ExpectAsync<OperationCanceledException>(() => vision.InspectAsync(model, image, cancel.Token));
    }

    private static async Task TestLlamaAsync()
    {
        var options = new ManagedOptions { CpuThreads = 3, PromptThreads = 0, GpuLayers = 0 };
        var paths = (@"C:\runtime\llama-server.exe", @"C:\models\test photo.gguf", @"C:\models\mmproj.gguf");
        var start = ManagedVision.LaunchOptions(options, paths, 49152, "test-key");
        var args = start.ArgumentList;
        string Arg(string key) => args[args.IndexOf(key) + 1];
        Check(Arg("-m") == paths.Item2 && Arg("--mmproj") == paths.Item3 && Arg("-tb") == "3", "Missing model, projector or thread fallback.");
        Check(!start.UseShellExecute && start.CreateNoWindow && args.Contains("--offline") && args.Contains("--no-mmproj-offload")
            && Arg("--host") == "127.0.0.1" && Arg("--port") == "49152" && start.Environment["LLAMA_API_KEY"] == "test-key",
            "Invalid offline llama.cpp launch settings.");

        // Existing-server mode must never fetch assets or launch a process.
        var existing = options with { UseExisting = true, Port = 18765 };
        var ct = CancellationToken.None;
        var progress = new Progress<string>();
        await ExpectAsync<ArgumentException>(() => ManagedVision.StartAsync(existing with { Port = 0 }, progress, ct, new FakeLlama()));
        await ExpectAsync<InvalidDataException>(() => ManagedVision.StartAsync(existing, progress, ct, new FakeLlama { Vision = false }));
        var server = new FakeLlama();
        await using var session = await ManagedVision.StartAsync(existing, progress, ct, server);
        var review = await session.InspectAsync([1, 2, 3], ct);
        Check(server.CheckedHealth && review == new VisionFinding(false, "Intentional close-up."), "Local vision review failed.");
        server.Finish = "length";
        await ExpectAsync<InvalidDataException>(() => session.InspectAsync([1, 2, 3], ct));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.InspectAsync([1], cancel.Token));
    }

    private sealed class FakeLlama : HttpMessageHandler
    {
        public bool CheckedHealth, Vision = true;
        public string Finish = "stop";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Authority) == "http://127.0.0.1:18765", "Non-local llama.cpp request.");
            switch (uri.AbsolutePath)
            {
                case "/health":
                    CheckedHealth = true;
                    return Json(new { status = "ok" });
                case "/props":
                    return Json(new { model_alias = "sample", modalities = new { vision = Vision } });
                case "/v1/chat/completions":
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Check(body.GetProperty("model").GetString() == "sample", "Unexpected existing-server model.");
                    var parts = body.GetProperty("messages")[0].GetProperty("content");
                    Check(parts[0].GetProperty("text").GetString() == VisionFinding.Prompt, "Missing review prompt.");
                    Check(parts[1].GetProperty("image_url").GetProperty("url").GetString() == "data:image/jpeg;base64,AQID", "Missing inline JPEG.");
                    Check(body.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean(), "Missing llama.cpp schema.");
                    var message = new { content = """{"flagged":false,"reason":"Intentional close-up."}""" };
                    return Json(new { choices = new[] { new { finish_reason = Finish, message } } });
                default:
                    throw new Exception($"Unexpected endpoint {uri}.");
            }
        }
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static async Task ExpectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool ok, string error)
    {
        if (!ok) throw new Exception(error);
    }

    private sealed class FakeOllama : HttpMessageHandler, IProgress<string>
    {
        public int Pulls, Chats;
        public bool ProgressSeen, CloudAlias;
        public CancellationTokenSource? CancelOnChat;
        public string Answer = """{"flagged":true,"reason":"Finger blocking the lens."}""";

        public void Report(string value) => ProgressSeen |= value.Contains("MB");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Authority) == "http://127.0.0.1:11434", "Non-local request.");
            if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/tags")
            {
                var models = new List<object> { new { name = "text" }, new { name = "vision:cloud" }, new { name = "alias", remote_model = "remote" } };
                if (Pulls > 0) models.Add(new { name = LocalVision.DefaultModel });
                return Json(new { models });
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var model = body.GetProperty("model").GetString();
            if (uri.AbsolutePath == "/api/show" && model == "text") return Json(new { capabilities = new[] { "completion" } });
            Check(request.Method == HttpMethod.Post && model == LocalVision.DefaultModel, "Unexpected model request.");
            switch (uri.AbsolutePath)
            {
                case "/api/pull":
                    Pulls++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                        {"status":"pulling","completed":500000,"total":1000000}
                        {"status":"success"}
                        """) };
                case "/api/show":
                    return Json(new { capabilities = new[] { "vision" }, remote_host = CloudAlias ? "example.invalid" : null });
                case "/api/chat":
                    Chats++;
                    CancelOnChat?.Cancel();
                    ct.ThrowIfCancellationRequested();
                    var message = body.GetProperty("messages")[0];
                    Check(message.GetProperty("images")[0].GetString() == "AQID", "Expected base64-encoded photo.");
                    Check(body.GetProperty("format").GetProperty("type").GetString() == "object", "Expected structured output.");
                    return Json(new { done = true, done_reason = "stop", message = new { content = Answer } });
                default:
                    throw new Exception($"Unexpected endpoint {uri}.");
            }
        }
    }
}
