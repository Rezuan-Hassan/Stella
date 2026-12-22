using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OsmoDive.Core;

/// <summary>
/// Local Ollama REST client calling <c>POST {baseUrl}/api/chat</c> with strict 20s timeout
/// and a compact prompt tuned for fast CPU-only inference.
/// </summary>
public sealed class OllamaSession : IBrain, IDisposable
{
    public const int TimeoutSeconds = 20;

    private const string CompactSystem = """
        You control a Windows PC. Output ONLY step lines, one per line, no prose, no markdown:
        click N "label" | type N "text" | key ctrl+s | scroll down 9 | open AppName | web youtube "query" | web google "query" | look | read | say "short answer" | done
        Rules:
        - Use only target numbers from the list.
        - Use web to open websites or search (never the address bar).
        - Use open AppName to start apps.
        - End with done or look.
        """;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex ThinkBlock = new(@"<think>[\s\S]*?</think>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly string baseUrl;
    private readonly string model;
    private readonly string system;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly object gate = new();
    private readonly HashSet<CancellationTokenSource> inflight = new();

    public static Action<string>? Diagnostics { get; set; }

    public OllamaSession(
        string baseUrl,
        string model,
        IEnumerable<string>? apps = null,
        HttpMessageHandler? handler = null)
    {
        this.baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? StellaConfig.DefaultOllamaBaseUrl : baseUrl).Trim().TrimEnd('/');
        this.model = string.IsNullOrWhiteSpace(model) ? StellaConfig.DefaultOllamaModel : model.Trim();
        system = CompactSystem.ReplaceLineEndings("\n");
        if (handler is null)
        {
            http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
            };
            ownsHttp = true;
        }
        else
        {
            http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
            ownsHttp = false;
        }
    }

    public void Dispose()
    {
        Stop();
        if (ownsHttp) http.Dispose();
    }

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
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (gate) inflight.Add(cts);
        string text;
        try
        {
            text = await SendAsync(turn, picture, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) inflight.Remove(cts);
        }

        foreach (var raw in text.Split('\n'))
        {
            cts.Token.ThrowIfCancellationRequested();
            foreach (var part in SplitPipesOutsideQuotes(raw.TrimEnd('\r')))
            {
                var line = part.Trim();
                if (line.Length > 0) yield return line;
            }
        }
    }

    private static IEnumerable<string> SplitPipesOutsideQuotes(string line)
    {
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (line[i] == '|' && !inQuotes)
            {
                yield return line[start..i];
                start = i + 1;
            }
        }
        yield return line[start..];
    }

    private async Task<string> SendAsync(string turn, Glimpse? picture, CancellationToken ct)
    {
        var url = new Uri(baseUrl + "/api/chat");
        var payload = BuildRequestJson(model, system, turn, picture);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, new UTF8Encoding(false), "application/json"),
        };

        Diagnostics?.Invoke($"[Active Provider] ollama model={model}");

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
            Diagnostics?.Invoke("[Ollama HTTP Status] timeout");
            throw new BrainError("Timed out waiting for Ollama", isTimeout: true);
        }
        catch (HttpRequestException)
        {
            Diagnostics?.Invoke("[Ollama HTTP Status] connection_failed");
            throw new BrainError($"Could not reach Ollama at {baseUrl}. Make sure Ollama is running.");
        }

        using (res)
        {
            var status = (int)res.StatusCode;
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Diagnostics?.Invoke($"[Ollama HTTP Status] {status}");
            if (!res.IsSuccessStatusCode)
            {
                Diagnostics?.Invoke($"[Raw Model Reply] {Clip(body, 400)}");
                throw status switch
                {
                    404 => new BrainError($"Ollama model '{model}' was not found. Run: ollama pull {model}"),
                    _ => new BrainError($"Ollama returned error {status}. Check that '{model}' is loaded."),
                };
            }
            var text = ExtractText(body);
            Diagnostics?.Invoke($"[Raw Model Reply] {Clip(text.Replace("\n", " | "), 400)}");
            return text;
        }
    }

    public static string BuildRequestJson(string model, string system, string turn, Glimpse? picture)
    {
        var userMsg = new JsonObject
        {
            ["role"] = "user",
            ["content"] = turn,
        };
        if (picture is { } g)
            userMsg["images"] = new JsonArray(g.Base64);

        var root = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["think"] = false,
            ["keep_alive"] = "15m",
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                userMsg),
            ["options"] = new JsonObject
            {
                ["temperature"] = 0.1,
                ["num_predict"] = 120,
                ["num_ctx"] = 2048,
            },
        };
        return root.ToJsonString(Json);
    }

    public static string ExtractText(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException)
        {
            Diagnostics?.Invoke($"[Raw Model Reply] unreadable JSON: {Clip(json, 400)}");
            throw new BrainError("Ollama returned an unreadable answer.");
        }

        var content = root?["message"]?["content"]?.GetValue<string>() ?? "";
        content = ThinkBlock.Replace(content, "");
        var closeIdx = content.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (closeIdx >= 0) content = content[(closeIdx + 8)..];
        content = content.Trim();

        if (content.Length == 0)
        {
            Diagnostics?.Invoke($"[Raw Model Reply] EMPTY content. rawJson={Clip(json, 600)}");
            throw new BrainError("Ollama returned no action");
        }
        return content;
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    /// <summary>Checks GET /api/tags to verify Ollama is reachable and the configured model exists locally.</summary>
    public static async Task<(bool Ok, string Message)> CheckAsync(StellaConfig config, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var client = handler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }
            : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
        var url = config.OllamaBaseUrl.TrimEnd('/') + "/api/tags";
        try
        {
            using var res = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return (false, $"Ollama returned error {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JsonNode.Parse(body);
            var models = root?["models"] as JsonArray;
            if (models is null || models.Count == 0)
                return (false, $"Ollama is running, but no models are installed. Run: ollama pull {config.OllamaModel}");

            var target = config.OllamaModel;
            var found = models.Any(m =>
            {
                var name = m?["name"]?.GetValue<string>() ?? "";
                return string.Equals(name, target, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, target + ":latest", StringComparison.OrdinalIgnoreCase);
            });
            return found
                ? (true, $"Ollama ready ({config.OllamaModel})")
                : (false, $"Model '{config.OllamaModel}' not found in Ollama. Run: ollama pull {config.OllamaModel}");
        }
        catch (HttpRequestException)
        {
            return (false, $"Could not reach Ollama at {config.OllamaBaseUrl}. Make sure Ollama is running.");
        }
        catch (TaskCanceledException)
        {
            return (false, $"Ollama timed out at {config.OllamaBaseUrl}.");
        }
        catch (JsonException)
        {
            return (false, "Ollama returned an unreadable model list.");
        }
    }
}
