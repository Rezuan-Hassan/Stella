using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OsmoDive.Core;

/// <summary>Swap this to use another AI provider.</summary>
public interface IBrain
{
    /// <summary>
    /// Plans one turn and yields one step line at a time. Cancelling the token stops waiting for the answer.
    /// Throws <see cref="BrainError"/> for a failure the user should hear about.
    /// </summary>
    IAsyncEnumerable<string> Lines(string turn, Glimpse? picture = null, CancellationToken cancellationToken = default);
    void Warm();
    void Stop();
    void Forget() { }
}

public sealed class BrainError : Exception
{
    public bool IsQuota { get; }
    public bool IsTimeout { get; }
    public BrainError(string message, bool isQuota = false, bool isTimeout = false) : base(message)
    {
        IsQuota = isQuota;
        IsTimeout = isTimeout;
    }
}

/// <summary>
/// Gemini REST client using <c>POST /v1beta/models/{model}:generateContent</c> with <c>x-goog-api-key</c>.
/// Supports system instructions, optional multimodal inline_data images, exponential backoff on HTTP 429,
/// and automatic fallback to a secondary Gemini model.
/// </summary>
public sealed class GeminiSession : IBrain, IDisposable
{
    public const string BaseEndpoint = "https://generativelanguage.googleapis.com/v1beta/models/";
    public const int MaxRetries = 2;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string apiKey;
    private readonly string primaryModel;
    private readonly string fallbackModel;
    private readonly bool preferFallback;
    private readonly string system;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly object gate = new();
    private readonly HashSet<CancellationTokenSource> inflight = new();

    /// <summary>Optional hook for diagnostics (never contains API keys or user speech).</summary>
    public static Action<string>? Diagnostics { get; set; }

    /// <summary>Raised when a daily or rate limit is reached and Stella needs to notify the user.</summary>
    public static Action<string>? QuotaAlert { get; set; }

    public GeminiSession(
        string apiKey,
        string model,
        string? fallbackModel = null,
        bool preferFallback = false,
        IEnumerable<string>? apps = null,
        HttpMessageHandler? handler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.apiKey = apiKey.Trim();
        primaryModel = string.IsNullOrWhiteSpace(model) ? StellaConfig.DefaultModel : model.Trim();
        this.fallbackModel = string.IsNullOrWhiteSpace(fallbackModel) ? StellaConfig.DefaultFallbackModel : fallbackModel.Trim();
        this.preferFallback = preferFallback;
        system = Prompt.Instructions(apps ?? Array.Empty<string>());
        this.delay = delay ?? Task.Delay;
        if (handler is null)
        {
            http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(45),
            };
            ownsHttp = true;
        }
        else
        {
            http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(45) };
            ownsHttp = false;
        }
    }

    public void Dispose()
    {
        Stop();
        if (ownsHttp) http.Dispose();
    }

    /// <summary>No warm-up API call is made so Free-Tier daily quota is never wasted.</summary>
    public void Warm() { }

    public void Stop()
    {
        List<CancellationTokenSource> all;
        lock (gate) { all = inflight.ToList(); inflight.Clear(); }
        foreach (var cts in all) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
    }

    public async IAsyncEnumerable<string> Lines(
        string turn,
        Glimpse? picture = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!StellaConfig.IsValidKey(apiKey))
            throw new BrainError("Missing Gemini API key. Open Stella settings to add your key to .env.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (gate) inflight.Add(cts);
        string text;
        try
        {
            text = await GenerateWithFallbackAsync(turn, picture, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) inflight.Remove(cts);
        }

        foreach (var raw in text.Split('\n'))
        {
            cts.Token.ThrowIfCancellationRequested();
            var line = raw.TrimEnd('\r');
            if (line.Length > 0) yield return line;
        }
    }

    private async Task<string> GenerateWithFallbackAsync(string turn, Glimpse? picture, CancellationToken ct)
    {
        // Use fallback model first for vision or complex ("strong") escalation when distinct.
        var startWithFallback = (preferFallback || picture is not null)
            && !string.Equals(fallbackModel, primaryModel, StringComparison.OrdinalIgnoreCase);

        var firstModel = startWithFallback ? fallbackModel : primaryModel;
        var secondModel = startWithFallback ? primaryModel : fallbackModel;
        var hasSecond = !string.Equals(firstModel, secondModel, StringComparison.OrdinalIgnoreCase);

        try
        {
            return await SendWithRetryAsync(firstModel, turn, picture, ct).ConfigureAwait(false);
        }
        catch (BrainError ex) when (hasSecond && (ex.IsQuota || ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)))
        {
            Diagnostics?.Invoke($"falling back from {firstModel} to {secondModel}");
            try
            {
                return await SendWithRetryAsync(secondModel, turn, picture, ct).ConfigureAwait(false);
            }
            catch (BrainError fallbackEx) when (fallbackEx.IsQuota)
            {
                const string quotaMsg = "You've hit today's free Gemini limit. Please try again later.";
                QuotaAlert?.Invoke(quotaMsg);
                throw new BrainError(quotaMsg, isQuota: true);
            }
        }
        catch (BrainError ex) when (ex.IsQuota)
        {
            const string quotaMsg = "You've hit today's free Gemini limit. Please try again later.";
            QuotaAlert?.Invoke(quotaMsg);
            throw new BrainError(quotaMsg, isQuota: true);
        }
    }

    private async Task<string> SendWithRetryAsync(string model, string turn, Glimpse? picture, CancellationToken ct)
    {
        var url = new Uri(BaseEndpoint + Uri.EscapeDataString(model) + ":generateContent");
        var payload = BuildRequestJson(system, turn, picture);

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, new UTF8Encoding(false), "application/json"),
            };
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            Diagnostics?.Invoke($"[Active Provider] gemini model={model}");

            HttpResponseMessage res;
            try
            {
                res = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                Diagnostics?.Invoke("[Gemini HTTP Status] timeout");
                throw new BrainError("Gemini took too long to answer, so I stopped. Try again.");
            }
            catch (HttpRequestException)
            {
                Diagnostics?.Invoke("[Gemini HTTP Status] connection_failed");
                throw new BrainError("Could not reach Gemini. Check your internet connection.");
            }

            using (res)
            {
                var status = (int)res.StatusCode;
                var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                Diagnostics?.Invoke($"[Gemini HTTP Status] {status}");
                if (res.IsSuccessStatusCode)
                {
                    var extracted = ExtractText(body);
                    Diagnostics?.Invoke($"[Raw Model Reply] {(extracted.Length > 400 ? extracted[..400] + "..." : extracted).Replace("\n", " | ")}");
                    return extracted;
                }
                if (status == 429 || IsResourceExhausted(body))
                {
                    Diagnostics?.Invoke($"gemini 429 on {model} (attempt {attempt + 1}/{MaxRetries + 1})");
                    if (attempt < MaxRetries)
                    {
                        var wait = BackoffDelay(res, attempt);
                        await delay(wait, ct).ConfigureAwait(false);
                        continue;
                    }
                    throw new BrainError("Gemini free-tier limit reached. Please try again shortly.", isQuota: true);
                }

                if (status == 503 && attempt < MaxRetries)
                {
                    Diagnostics?.Invoke($"gemini 503 on {model} (attempt {attempt + 1}/{MaxRetries + 1})");
                    await delay(TimeSpan.FromSeconds(1 << attempt), ct).ConfigureAwait(false);
                    continue;
                }

                Diagnostics?.Invoke($"gemini HTTP {status} on {model}");
                throw status switch
                {
                    400 => new BrainError("Gemini could not understand that request. Try again."),
                    401 or 403 => new BrainError("Your Gemini API key was rejected. Check GEMINI_API_KEY in Stella settings."),
                    404 => new BrainError($"Gemini model '{model}' was not found."),
                    503 => new BrainError("Gemini is busy right now. Try again in a moment."),
                    _ => new BrainError($"Gemini returned error {status}. Try again."),
                };
            }
        }
        throw new BrainError("Gemini free-tier limit reached. Please try again shortly.", isQuota: true);
    }

    private static TimeSpan BackoffDelay(HttpResponseMessage res, int attempt)
    {
        if (res.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta > TimeSpan.FromSeconds(4) ? TimeSpan.FromSeconds(4) : delta;
        return TimeSpan.FromSeconds(1 << attempt); // 1s, 2s
    }

    private static bool IsResourceExhausted(string body) =>
        body.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase);

    public static string BuildRequestJson(string system, string turn, Glimpse? picture)
    {
        var parts = new JsonArray();
        if (picture is { } g)
        {
            parts.Add(new JsonObject
            {
                ["inline_data"] = new JsonObject
                {
                    ["mime_type"] = g.MimeType,
                    ["data"] = g.Base64,
                },
            });
        }
        parts.Add(new JsonObject { ["text"] = turn });

        var root = new JsonObject
        {
            ["system_instruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = system }),
            },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = parts,
            }),
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.2,
                ["maxOutputTokens"] = 512,
            },
        };
        return root.ToJsonString(Json);
    }

    public static string ExtractText(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { throw new BrainError("Gemini returned an unreadable answer."); }

        if (root?["candidates"] is not JsonArray { Count: > 0 } candidates)
            throw new BrainError("Gemini returned an empty answer.");

        var parts = candidates[0]?["content"]?["parts"] as JsonArray;
        if (parts is null || parts.Count == 0)
            throw new BrainError("Gemini returned no steps.");

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (part?["text"] is JsonValue v && v.TryGetValue<string>(out var t))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t);
            }
        }
        var result = sb.ToString().Trim();
        if (result.Length == 0) throw new BrainError("Gemini returned no steps.");
        return result;
    }

    /// <summary>Quick connectivity/key check used by Settings only when the user explicitly clicks Test Key.</summary>
    public static async Task<(bool Ok, string Message)> CheckKeyAsync(StellaConfig config, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (!config.HasApiKey)
            return (false, "Paste your Gemini API key below to get started.");
        using var session = new GeminiSession(config.ApiKey, config.Model, config.FallbackModel, handler: handler);
        try
        {
            var got = new List<string>();
            await foreach (var line in session.Lines("App: none\nTargets:\n(none)\nRequest: reply done", cancellationToken: ct))
                got.Add(line);
            return got.Count > 0 ? (true, "Gemini is ready.") : (false, "Gemini returned an empty answer.");
        }
        catch (BrainError e) { return (false, e.Message); }
        catch (OperationCanceledException) { return (false, "Key check cancelled."); }
    }
}
