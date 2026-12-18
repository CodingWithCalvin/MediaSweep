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
        CheckEvidence();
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
        const string sideways = "The rooftops and treetops point left. Rotate 90° clockwise.";
        ollama.Answer = JsonSerializer.Serialize(new { issue = "orientation", reason = sideways });
        Check(await vision.InspectAsync(model, image, ct) == new VisionFinding(true, sideways),
            "Preserve the model's visual evidence and suggested direction.");
        ollama.Answer = """{"reason":"Missing the decision."}""";
        await ExpectAsync<JsonException>(() => vision.InspectAsync(model, image, ct));
        ollama.Answer = """{"issue":"obstruction","reason":""}""";
        await ExpectAsync<InvalidDataException>(() => vision.InspectAsync(model, image, ct));
        using var cancel = new CancellationTokenSource();
        ollama.CancelOnChat = cancel;
        await ExpectAsync<OperationCanceledException>(() => vision.InspectAsync(model, image, cancel.Token));
    }

    private static void CheckEvidence()
    {
        static VisionFinding Parse(string issue, string reason) =>
            VisionFinding.Parse(JsonSerializer.Serialize(new { issue, reason }));

        string[] captions =
        [
            "a decorated christmas tree with balls and lights",
            "A photo of a snow-covered tree on the left.",
            "A person holding a camera and a lens.",
            "A decorated ceiling with a chandelier.",
            "A person looking sideways at the camera.",
            "The image has no visible obstruction.",
            "The lens isn't blocked by the hand.",
            "The scene is not upside down.",
            "Rotate 90° clockwise.",
            "There may be a problem."
        ];
        foreach (var caption in captions)
        {
            Check(!VisionFinding.HasEvidence(caption), $"Unsupported historical flag: {caption}");
            foreach (var issue in new[] { "obstruction", "accidental_framing", "orientation" })
            {
                var finding = Parse(issue, caption);
                Check(!finding.Flagged && finding.Reason != caption, $"Unsupported {issue} flag: {caption}");
            }
        }
        const string obstruction = "A thumb covers the left side of the lens.";
        Check(Parse("obstruction", obstruction).Flagged && !Parse("none", obstruction).Flagged &&
              !Parse("orientation", obstruction).Flagged && !Parse("unknown", obstruction).Flagged,
            "Require a supported issue that matches the explanation.");
        Check(Parse("accidental_framing", "The ceiling fills the frame with no visible subject.").Flagged &&
              Parse("accidental_framing", "The camera shows the inside of a pocket.").Flagged &&
              Parse("orientation", "The scene is sideways. Rotate 90° clockwise.").Flagged,
            "Keep specific framing and orientation findings.");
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
        Check(server.CheckedHealth && !review.Flagged, "Local vision review failed.");
        server.Answer = """{"issue":"orientation","reason":"An evergreen tree with lights."}""";
        Check(!(await session.InspectAsync([1, 2, 3], ct)).Flagged, "A llama.cpp caption became a flag.");
        const string inverted = "The people stand with their feet above their heads. Rotate 180°.";
        server.Answer = JsonSerializer.Serialize(new { issue = "orientation", reason = inverted });
        Check(await session.InspectAsync([1, 2, 3], ct) == new VisionFinding(true, inverted),
            "Keep an upside-down finding actionable without changing the result format.");
        server.Finish = "length";
        await ExpectAsync<InvalidDataException>(() => session.InspectAsync([1, 2, 3], ct));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.InspectAsync([1], cancel.Token));
    }

    private static void CheckReviewRequest(string? prompt, JsonElement schema)
    {
        Check(prompt is VisionFinding.Prompt && prompt.Contains("sideways") && prompt.Contains("upside-down") &&
              prompt.Contains("caption"), "Both backends must request evidence and reject captions.");
        var fields = schema.GetProperty("properties");
        Check(schema.GetProperty("type").GetString() == "object" &&
              fields.GetProperty("issue").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
                  .SequenceEqual(["none", "obstruction", "accidental_framing", "orientation"]) &&
              fields.GetProperty("reason").GetProperty("description").GetString()?.Contains("rotation") == true,
            "Require an explicit issue and request rotation guidance in the reason field.");
    }

    private sealed class FakeLlama : HttpMessageHandler
    {
        public bool CheckedHealth, Vision = true;
        public string Finish = "stop";
        public string Answer = """{"issue":"none","reason":"Intentional close-up."}""";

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
                    Check(parts[1].GetProperty("image_url").GetProperty("url").GetString() == "data:image/jpeg;base64,AQID", "Missing inline JPEG.");
                    var format = body.GetProperty("response_format").GetProperty("json_schema");
                    Check(format.GetProperty("strict").GetBoolean(), "Missing llama.cpp schema.");
                    CheckReviewRequest(parts[0].GetProperty("text").GetString(), format.GetProperty("schema"));
                    var message = new { content = Answer };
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
        public string Answer = """{"issue":"obstruction","reason":"Finger blocking the lens."}""";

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
                    CheckReviewRequest(message.GetProperty("content").GetString(), body.GetProperty("format"));
                    return Json(new { done = true, done_reason = "stop", message = new { content = Answer } });
                default:
                    throw new Exception($"Unexpected endpoint {uri}.");
            }
        }
    }
}
