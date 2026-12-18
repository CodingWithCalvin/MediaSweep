using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ImageMagick;

namespace MediaSweep.Desktop.Tests;

internal static class VisionTests
{
    public static async Task RunAsync()
    {
        CheckEvidence();
        CheckRotation();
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
        ollama.Answer = """{"issue":"obstruction","reason":""}""";
        Check(!(await vision.InspectAsync(model, image, ct)).Flagged, "An empty explanation cannot support a flag.");
        ollama.Answer = """{"reason":"Missing the decision."}""";
        await ExpectAsync<JsonException>(() => vision.InspectAsync(model, image, ct));
        ollama.Answer = """{"issue":"obstruction","reason":null}""";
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
            "Use accidental_framing only for a pocket interior or just floor or ceiling with no subject. Otherwise set issue=non. A",
            "a POCKET interior, or just floor\nor ceiling with no subject",
            "camera strap, phone case or lens cap covers the lens.",
            "Use obstruction only if a finger covers the lens.",
            "A pocket interior.",
            "Only the floor and two people on the couch.",
            "A person is holding a dog inside a pocket.",
            "Two people holding two dogs on a couch.",
            "a decorated christmas tree with balls and lights",
            "A photo of a snow-covered tree on the left.",
            "A person holding a camera and a lens.",
            "A decorated ceiling with a chandelier.",
            "A person looking sideways at the camera.",
            "A dog is blocking the view of a person behind it.",
            "Two puppies are blocking the subject in the background.",
            "The camera lens is partially obscured by a dog's nose.",
            "The dog blocks the view of a hand holding the ball.",
            "The dog's head points left, blocking the view.",
            "Only the floor and a puppy are visible.",
            "A golden retriever covers the left side of the frame.",
            "A person in the foreground is blocking the camera.",
            "The subject is hidden by a tree.",
            "The image has no visible obstruction.",
            "The lens isn't blocked by the hand.",
            "The scene is not upside down.",
            "Rotate 90° clockwise.",
            "There may be a problem."
        ];
        foreach (var caption in captions)
        {
            Check(!VisionFinding.HasEvidence(caption), $"Unsupported historical flag: {caption}");
            foreach (var issue in new[] { "obstruction", "accidental_framing" })
            {
                var finding = Parse(issue, caption);
                Check(!finding.Flagged && finding.Reason != caption, $"Unsupported {issue} flag: {caption}");
            }
        }
        const string obstruction = "A thumb covers the left side of the lens.";
        Check(Parse("obstruction", obstruction).Flagged && !Parse("none", obstruction).Flagged &&
              !Parse("accidental_framing", obstruction).Flagged && !Parse("unknown", obstruction).Flagged,
            "Require a supported issue that matches the explanation.");
        Check(Parse("obstruction", "A finger blocks the camera lens in this photo of a dog.").Flagged &&
              Parse("obstruction", "The lens is partially covered by a camera strap.").Flagged &&
              !Parse("obstruction", "").Flagged,
            "A named lens obstruction still matters in a pet portrait.");
        Check(Parse("accidental_framing", "The ceiling fills the frame with no visible subject.").Flagged &&
              Parse("accidental_framing", "Only the floor is visible.").Flagged &&
              Parse("accidental_framing", "The camera shows the inside of a pocket.").Flagged,
            "Keep specific framing findings.");

        Check(VisionFinding.HasEvidence("The rooftops and treetops point left. Rotate 90° clockwise.") &&
              VisionFinding.HasEvidence("The sky is on the left with the ground on the right.") &&
              VisionFinding.HasEvidence("The people stand with their feet above their heads. Rotate 180°."),
            "Retain orientation evidence in older scans.");
    }

    private static void CheckRotation()
    {
        foreach (var (turns, fix) in new[] { (1, "90° counterclockwise"), (2, "180°"), (3, "90° clockwise") })
        {
            var suggestion = RotationDetector.Suggest(turns, 0.65f, 0, 0.65f);
            Check(suggestion.Flagged && suggestion.Reason.Contains(fix), $"Expected {fix} at the confidence threshold.");
        }
        Check(!RotationDetector.Suggest(0, 1f, 0, 1f).Flagged, "Leave an upright photo alone.");
        Check(!RotationDetector.Suggest(1, 0.649f, 0, 1f).Flagged &&
              !RotationDetector.Suggest(1, 1f, 0, 0.649f).Flagged,
            "Require confidence in both the initial prediction and the rotated preview.");
        Check(!RotationDetector.Suggest(3, 1f, 1, 1f).Flagged, "The corrected preview must be upright.");

        // Exercise the packaged model and native runtime without assuming a prediction for a solid color.
        using var detector = new RotationDetector(1);
        using var image = new MagickImage(MagickColors.CornflowerBlue, 160, 120);
        detector.Inspect(image.ToByteArray(MagickFormat.Jpeg));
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
        server.Answer = """{"issue":"obstruction","reason":"An evergreen tree with lights."}""";
        Check(!(await session.InspectAsync([1, 2, 3], ct)).Flagged, "A llama.cpp caption became a flag.");
        server.Answer = """{"issue":"accidental_framing","reason":"The camera shows the inside of a pocket."}""";
        Check((await session.InspectAsync([1, 2, 3], ct)).Flagged, "Keep a supported llama.cpp framing finding.");
        server.TokenLimits.Clear();
        server.TruncateNext = true;
        Check((await session.InspectAsync([1, 2, 3], ct)).Flagged && server.TokenLimits.SequenceEqual([160, 320]),
            "Retry a truncated llama.cpp review once with more room for a complete answer.");
        server.TokenLimits.Clear();
        server.Finish = "length";
        await ExpectAsync<InvalidDataException>(() => session.InspectAsync([1, 2, 3], ct));
        Check(server.TokenLimits.SequenceEqual([160, 320]), "Never accept a length-limited reply, even if the JSON looks complete.");
        server.TokenLimits.Clear();
        server.Refusal = "Declined";
        await ExpectAsync<InvalidDataException>(() => session.InspectAsync([1, 2, 3], ct));
        Check(server.TokenLimits.Count == 1, "Do not retry a declined review.");
        server.Refusal = null;
        server.Finish = "stop";
        server.Answer = "";
        await ExpectAsync<InvalidDataException>(() => session.InspectAsync([1, 2, 3], ct));
        Check(server.TokenLimits.Count == 2, "An empty reply should skip the photo.");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.InspectAsync([1], cancel.Token));
    }

    private static void CheckReviewRequest(string? prompt, JsonElement schema)
    {
        Check(prompt is VisionFinding.Prompt && prompt.Contains("caption") && prompt.Contains("Dogs"),
            "Both backends must distinguish accidental shots from captions and pet portraits.");
        var fields = schema.GetProperty("properties");
        Check(schema.GetProperty("type").GetString() == "object" &&
              schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["issue", "reason"]) &&
              fields.EnumerateObject().Count() == 2 && fields.GetProperty("reason").GetProperty("type").GetString() == "string" &&
              fields.GetProperty("reason").GetProperty("maxLength").GetInt32() == 120 &&
              fields.GetProperty("issue").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
                  .SequenceEqual(["none", "obstruction", "accidental_framing"]),
            "Ask the general model only for an accident classification and its supporting evidence.");
    }

    private sealed class FakeLlama : HttpMessageHandler
    {
        public bool CheckedHealth, Vision = true;
        public bool TruncateNext;
        public readonly List<int> TokenLimits = [];
        public string? Refusal;
        public string Finish = "stop";
        public string Answer = """{"issue":"none","reason":""}""";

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
                    TokenLimits.Add(body.GetProperty("max_tokens").GetInt32());
                    if (TruncateNext)
                    {
                        TruncateNext = false;
                        return Json(new { choices = new[] { new { finish_reason = "length", message = new { content = "{\"issue\":" } } } });
                    }
                    var message = new { content = Answer, refusal = Refusal };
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
