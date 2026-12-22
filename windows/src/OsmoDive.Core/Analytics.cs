using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OsmoDive.Core;

/// <summary>
/// Local-only analytics stub. Stella does not send telemetry to any upstream server.
/// </summary>
public static class Analytics
{
    public const string ProjectKey = "";
    public static readonly Uri Endpoint = new("https://localhost/");
    public const string PrivacyLink = "";
    public const string ToggleTitle = "Anonymous usage data";
    public const string ToggleNote = "Disabled in Stella. Nothing leaves your PC except requests sent to your Gemini API key.";
    public const string Notice = "";
    public const int MostQueued = 500;
    public const int BatchSize = 100;

    public enum Kind { Int, Bool, OneOf, Token, Frames }
    public sealed record Rule(Kind Kind, int Most = 0, IReadOnlySet<string>? Values = null);

    private static Rule One(params string[] v) => new(Kind.OneOf, 0, new HashSet<string>(v, StringComparer.Ordinal));
    private static Rule Token(int most) => new(Kind.Token, most);
    private static readonly Rule Int = new(Kind.Int), Bool = new(Kind.Bool);

    public static readonly IReadOnlyDictionary<string, Rule> Rules = new Dictionary<string, Rule>
    {
        ["app"] = One("stella"),
        ["platform"] = One("windows"),
        ["version"] = Token(32),
        ["os"] = One("windows"),
        ["os_version"] = Token(24),
        ["arch"] = One("arm64", "x86_64", "x64", "x86", "arm"),
        ["engine"] = One("parakeet", "whisper", "none"),
        ["ai_provider"] = One("gemini"),
        ["language"] = Token(3),
        ["step"] = One("gemini_key", "speech", "mic"),
        ["status"] = One("started", "done", "failed"),
        ["error_kind"] = Token(64),
        ["seconds"] = Int,
        ["install_seconds"] = Int,
        ["load_ms"] = Int,
        ["outcome"] = One("finished", "failed", "cancelled"),
        ["steps"] = Int,
        ["total_ms"] = Int,
        ["first_response_ms"] = Int,
        ["lane"] = One("instant", "plan", "strong"),
        ["error_type"] = Token(80),
        ["frames"] = new(Kind.Frames),
        ["source"] = One("crash", "ui", "task", "unclean_exit", "exception"),
        ["fatal"] = Bool,
        ["setting"] = One("asks", "hands_free", "wake_word", "pictures", "talk_key", "type_hotkey",
                          "engine", "whisper_model", "microphone"),
        ["value"] = Token(32),
    };

    public static readonly IReadOnlySet<string> Common = new HashSet<string> { "app", "platform", "version" };
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Events = new Dictionary<string, IReadOnlySet<string>>();
    public static readonly IReadOnlySet<string> Fixed = new HashSet<string> { "$ip", "$geoip_disable", "$process_person_profile" };
    public static IReadOnlySet<string> AllKeys => Rules.Keys.Concat(Fixed).Append("distinct_id").ToHashSet();

    public static bool Allowed(bool optedIn, IReadOnlyDictionary<string, string?>? environment = null) => false;
    public static object? Clean(string key, object? value) => null;
    public static JsonObject? Payload(string ev, IReadOnlyDictionary<string, object?> properties, string installId, string platform, string version,
                                      DateTimeOffset? at = null, Guid? uuid = null) => null;
    public static string Lane(string raw) => raw is "instant" ? raw : raw.EndsWith("-strong", StringComparison.Ordinal) ? "strong" : "plan";
    public static string Frames(IEnumerable<string> lines, int most = 6) => "";
}

public sealed class AnalyticsRecorder : IDisposable
{
    public delegate Task<bool> Transport(byte[] body, CancellationToken token);
    public AnalyticsRecorder(string folder, string platform, string version, bool optedIn, string key = "",
                             IReadOnlyDictionary<string, string?>? environment = null, Transport? transport = null) { }
    public bool IsEnabled => false;
    public int Pending => 0;
    public void SetOptedIn(bool on) { }
    public void Track(string ev, IReadOnlyDictionary<string, object?>? properties = null) { }
    public void RecordNow(string ev, IReadOnlyDictionary<string, object?> properties) { }
    public void DailyActive(DateTime? now = null) { }
    public void Start(double seconds = 60) { }
    public Task FlushAsync() => Task.CompletedTask;
    public void Finish(TimeSpan? wait = null) { }
    public void Dispose() { }
    public static Task<bool> Post(byte[] body, CancellationToken token) => Task.FromResult(false);
}
