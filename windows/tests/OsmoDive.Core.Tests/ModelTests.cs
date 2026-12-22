using System.Net;
using System.Text;
using System.Text.Json;

namespace OsmoDive.Core.Tests;

public class ModelTests
{
    private sealed class FakeGeminiHandler : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new();
        public readonly List<string> Bodies = new();
        private readonly Queue<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> queue = new();

        public void Enqueue(HttpStatusCode status, string body, TimeSpan? retryAfter = null) =>
            queue.Enqueue((status, body, retryAfter));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body, retryAfter) = queue.Count > 0 ? queue.Dequeue() : (HttpStatusCode.OK, OkResponse("done"), null);
            var res = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (retryAfter is { } ra) res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(ra);
            return res;
        }
    }

    private static string OkResponse(string text) => JsonSerializer.Serialize(new
    {
        candidates = new[]
        {
            new
            {
                content = new
                {
                    parts = new[] { new { text } },
                },
            },
        },
    });

    private static async Task<(List<string> Lines, string? Error, bool IsQuota)> Collect(IBrain brain, string turn = "hi", Glimpse? picture = null)
    {
        var lines = new List<string>();
        try { await foreach (var l in brain.Lines(turn, picture)) lines.Add(l); return (lines, null, false); }
        catch (BrainError e) { return (lines, e.Message, e.IsQuota); }
    }

    [Fact]
    public async Task GeminiSendsKeyHeaderSystemInstructionAndParsesSteps()
    {
        var fake = new FakeGeminiHandler();
        fake.Enqueue(HttpStatusCode.OK, OkResponse("click 8\nlook\ndone"));
        using var session = new GeminiSession("test-key-123456", "gemini-3.5-flash-lite", "gemini-3.8-flash", handler: fake);
        var r = await Collect(session, "open settings");
        Assert.Null(r.Error);
        Assert.Equal(new[] { "click 8", "look", "done" }, r.Lines);
        Assert.Contains("gemini-3.5-flash-lite:generateContent", fake.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal("test-key-123456", fake.Requests[0].Headers.GetValues("x-goog-api-key").Single());
        Assert.Contains("system_instruction", fake.Bodies[0]);
        Assert.DoesNotContain("inline_data", fake.Bodies[0]);
    }

    [Fact]
    public async Task GeminiAttachesInlineDataAndUsesFallbackModelForPictures()
    {
        var fake = new FakeGeminiHandler();
        fake.Enqueue(HttpStatusCode.OK, OkResponse("done"));
        using var session = new GeminiSession("test-key-123456", "gemini-3.5-flash-lite", "gemini-3.8-flash", handler: fake);
        var pic = new Glimpse(new byte[] { 1, 2, 3 }, 10, 10, RectD.Zero, false, "image/jpeg");
        var r = await Collect(session, "what is on screen", pic);
        Assert.Null(r.Error);
        Assert.Contains("gemini-3.8-flash:generateContent", fake.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Contains("inline_data", fake.Bodies[0]);
        Assert.Contains("image/jpeg", fake.Bodies[0]);
        Assert.Contains("AQID", fake.Bodies[0]);
    }

    [Fact]
    public async Task GeminiRetries429AndFallsBackToSecondaryModel()
    {
        var fake = new FakeGeminiHandler();
        fake.Enqueue(HttpStatusCode.TooManyRequests, "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}");
        fake.Enqueue(HttpStatusCode.TooManyRequests, "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}");
        fake.Enqueue(HttpStatusCode.TooManyRequests, "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}");
        fake.Enqueue(HttpStatusCode.OK, OkResponse("done"));
        var delays = 0;
        using var session = new GeminiSession(
            "test-key-123456", "gemini-3.5-flash-lite", "gemini-3.8-flash", handler: fake,
            delay: (_, _) => { delays++; return Task.CompletedTask; });
        var r = await Collect(session, "hello");
        Assert.Null(r.Error);
        Assert.Equal(new[] { "done" }, r.Lines);
        Assert.Equal(2, delays);
        Assert.Equal(4, fake.Requests.Count);
        Assert.Contains("gemini-3.8-flash:generateContent", fake.Requests[3].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task GeminiReportsQuotaWhenBothModelsExhausted()
    {
        var fake = new FakeGeminiHandler();
        for (int i = 0; i < 6; i++)
            fake.Enqueue(HttpStatusCode.TooManyRequests, "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}");
        string? alerted = null;
        GeminiSession.QuotaAlert = msg => alerted = msg;
        try
        {
            using var session = new GeminiSession(
                "test-key-123456", "gemini-3.5-flash-lite", "gemini-3.8-flash", handler: fake,
                delay: (_, _) => Task.CompletedTask);
            var r = await Collect(session, "hello");
            Assert.True(r.IsQuota);
            Assert.NotNull(alerted);
        }
        finally { GeminiSession.QuotaAlert = null; }
    }

    [Fact]
    public void StellaConfigParsesAndWritesEnvFiles()
    {
        var dir = Directory.CreateTempSubdirectory("stella-env-").FullName;
        try
        {
            var envFile = Path.Combine(dir, ".env");
            File.WriteAllText(envFile, "# comment\nGEMINI_API_KEY=\"abc1234567890\"\nSTELLA_WAKE_WORD=hey stella\n");
            var cfg = StellaConfig.Load(dir, _ => null);
            Assert.Equal("abc1234567890", cfg.ApiKey);
            Assert.Equal(StellaConfig.DefaultModel, cfg.Model);
            Assert.Equal(StellaConfig.DefaultFallbackModel, cfg.FallbackModel);
            Assert.Equal("hey stella", cfg.WakeWord);
            Assert.True(cfg.HasApiKey);

            StellaConfig.WriteValue(envFile, StellaConfig.KeyVar, "newkey987654321");
            var updated = StellaConfig.Load(dir, _ => null);
            Assert.Equal("newkey987654321", updated.ApiKey);
            Assert.Equal("hey stella", updated.WakeWord);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OpenTalkStripsConfigurableWakeWord()
    {
        Assert.Equal("open notepad", OpenTalk.StripWakeWord("Stella, open notepad", "stella"));
        Assert.Equal("open notepad", OpenTalk.StripWakeWord("Hey Stella! please open notepad", "stella"));
        Assert.Equal("snap left", OpenTalk.StripWakeWord("Hey Stella, snap left", "hey stella"));
        Assert.Equal("open calculator", OpenTalk.StripWakeWord("...stela, open calculator", "stella"));
        Assert.Equal("open notepad", OpenTalk.StripWakeWord("Stellar! open notepad", "stella"));
        Assert.Equal("open notepad", OpenTalk.StripWakeWord("Still a, open notepad", "stella"));
        Assert.Equal("open notepad", OpenTalk.StripWakeWord("Is Stella open notepad", "stella"));
        Assert.True(OpenTalk.Calls("Still a."));
        Assert.True(OpenTalk.Calls("Is Stella?"));
        Assert.Null(OpenTalk.StripWakeWord("Stella, snap left", "hey stella"));
        Assert.Null(OpenTalk.StripWakeWord("open notepad", "stella"));
        Assert.Null(OpenTalk.StripWakeWord("stella", "stella"));
    }

    [Fact]
    public void ModelChoiceAlwaysUsesGemini()
    {
        var json = JsonSerializer.Serialize(new ModelChoice(ModelKind.Gemini));
        Assert.Contains("\"kind\":\"gemini\"", json);
        Assert.Equal(ModelKind.Gemini, JsonSerializer.Deserialize<ModelChoice>(json)!.Kind);
    }

    [Fact]
    public void VadDetectorDetectsOnsetSilenceAndMaxClip()
    {
        var vad = new VadDetector(threshold: 0.03, onsetMs: 300, silenceCutoffMs: 1200, maxClipMs: 12000, preRollMs: 300, calibrationMs: 0);
        const int rate = 16000;
        var quiet = new float[1600]; // 100 ms silence
        var loud = Enumerable.Repeat(0.08f, 1600).ToArray(); // 100 ms speech

        Assert.Null(vad.Feed(quiet, rate));
        Assert.False(vad.Speaking);

        // 300 ms above threshold triggers speech onset.
        Assert.Null(vad.Feed(loud, rate));
        Assert.Null(vad.Feed(loud, rate));
        Assert.Null(vad.Feed(loud, rate));
        Assert.True(vad.Speaking);

        // 1.2 s of silence ends the utterance.
        (float[] Samples, int SampleRate)? done = null;
        for (int i = 0; i < 12; i++) done = vad.Feed(quiet, rate);
        Assert.NotNull(done);
        Assert.False(vad.Speaking);
        Assert.True(done.Value.Samples.Length >= loud.Length * 3 + quiet.Length * 12);
    }

    [Fact]
    public void RouterMatchesWin32WindowActions()
    {
        var router = new Router();
        Assert.Equal(new Local.WindowOp(WindowAction.SnapLeft), router.Match("snap left", 0));
        Assert.Equal(new Local.WindowOp(WindowAction.SnapRight, "chrome"), router.Match("snap chrome to the right", 0));
        Assert.Equal(new Local.WindowOp(WindowAction.Maximize), router.Match("maximize", 0));
        Assert.Equal(new Local.WindowOp(WindowAction.Minimize, "notepad"), router.Match("minimize notepad", 0));
        Assert.Equal(new Local.WindowOp(WindowAction.Restore), router.Match("restore window", 0));
        Assert.Equal(new Local.WindowOp(WindowAction.Center), router.Match("center", 0));
    }

    [Fact]
    public async Task OllamaSessionStripsThinkBlocksAndParsesSteps()
    {
        var fake = new FakeGeminiHandler();
        fake.Enqueue(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            message = new { content = "<think>planning...</think>\nopen notepad\ndone" },
        }));
        using var session = new OllamaSession("http://localhost:11434", "qwen3:4b", handler: fake);
        var r = await Collect(session, "open notepad");
        Assert.Null(r.Error);
        Assert.Equal(new[] { "open notepad", "done" }, r.Lines);
        Assert.Equal("http://localhost:11434/api/chat", fake.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Contains("\"think\":false", fake.Bodies[0]);
    }
}
