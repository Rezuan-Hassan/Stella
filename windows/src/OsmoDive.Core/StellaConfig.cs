using System.Text;

namespace OsmoDive.Core;

/// <summary>
/// Stella configuration loaded from a local .env file (app folder or windows/ root)
/// with fallback to Windows environment variables. Never hardcodes API keys.
/// </summary>
public sealed record StellaConfig(
    string Provider,
    string ApiKey,
    string Model,
    string FallbackModel,
    string OllamaBaseUrl,
    string OllamaModel,
    string WakeWord,
    string? EnvPath = null)
{
    public const string DefaultProvider = "gemini";
    public const string DefaultModel = "gemini-3.5-flash-lite";
    public const string DefaultFallbackModel = "gemini-3.8-flash";
    public const string DefaultOllamaBaseUrl = "http://localhost:11434";
    public const string DefaultOllamaModel = "qwen2.5:7b";
    public const string DefaultWakeWord = "stella";

    public const string ProviderVar = "AI_PROVIDER";
    public const string KeyVar = "GEMINI_API_KEY";
    public const string ModelVar = "GEMINI_MODEL";
    public const string FallbackModelVar = "GEMINI_FALLBACK_MODEL";
    public const string OllamaBaseUrlVar = "OLLAMA_BASE_URL";
    public const string OllamaModelVar = "OLLAMA_MODEL";
    public const string WakeWordVar = "STELLA_WAKE_WORD";

    public bool IsOllama => string.Equals(Provider, "ollama", StringComparison.OrdinalIgnoreCase);
    public bool HasApiKey => IsValidKey(ApiKey);
    public bool IsReady => IsOllama
        ? !string.IsNullOrWhiteSpace(OllamaBaseUrl) && !string.IsNullOrWhiteSpace(OllamaModel)
        : HasApiKey;

    public string ActiveModelName => IsOllama ? OllamaModel : Model;

    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var k = key.Trim();
        return k.Length >= 10
            && !k.Equals("your_gemini_api_key_here", StringComparison.OrdinalIgnoreCase)
            && !k.Contains("placeholder", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Searches the app directory, current directory, and ancestor folders (such as windows/ root) for a .env file.
    /// </summary>
    public static string? FindEnvFile(string? baseDir = null)
    {
        var starts = new List<string>();
        if (!string.IsNullOrEmpty(baseDir)) starts.Add(baseDir);
        starts.Add(AppContext.BaseDirectory);
        starts.Add(Environment.CurrentDirectory);

        foreach (var start in starts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var dir = start;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(dir); depth++)
            {
                var candidate = Path.Combine(dir, ".env");
                if (File.Exists(candidate)) return candidate;
                var winCandidate = Path.Combine(dir, "windows", ".env");
                if (File.Exists(winCandidate)) return winCandidate;
                if (File.Exists(Path.Combine(dir, "OsmoDive.Windows.slnx")) || Directory.Exists(Path.Combine(dir, ".git")))
                    break;
                dir = Path.GetDirectoryName(dir) ?? "";
            }
        }
        return null;
    }

    /// <summary>Where to save a pasted API key: existing .env if found, otherwise next to the executable.</summary>
    public static string SavePath(string? baseDir = null)
    {
        if (FindEnvFile(baseDir) is { } found) return found;
        var dir = string.IsNullOrEmpty(baseDir) ? AppContext.BaseDirectory : baseDir;
        return Path.Combine(dir, ".env");
    }

    public static StellaConfig Load(string? baseDir = null, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var envPath = FindEnvFile(baseDir);
        var values = envPath is not null && File.Exists(envPath)
            ? ParseEnv(File.ReadAllText(envPath))
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Pick(string name, string fallback)
        {
            if (values.TryGetValue(name, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile))
                return fromFile.Trim();
            var fromOs = getEnv(name);
            if (!string.IsNullOrWhiteSpace(fromOs))
                return fromOs.Trim();
            return fallback;
        }

        var provider = Pick(ProviderVar, DefaultProvider).ToLowerInvariant();
        if (provider is not ("gemini" or "ollama")) provider = DefaultProvider;

        return new StellaConfig(
            Provider: provider,
            ApiKey: Pick(KeyVar, ""),
            Model: Pick(ModelVar, DefaultModel),
            FallbackModel: Pick(FallbackModelVar, DefaultFallbackModel),
            OllamaBaseUrl: Pick(OllamaBaseUrlVar, DefaultOllamaBaseUrl).TrimEnd('/'),
            OllamaModel: Pick(OllamaModelVar, DefaultOllamaModel),
            WakeWord: NormalizeWakeWord(Pick(WakeWordVar, DefaultWakeWord)),
            EnvPath: envPath);
    }

    public static string NormalizeWakeWord(string? raw)
    {
        var w = (raw ?? "").Trim().ToLowerInvariant();
        return w is "hey stella" or "stella" ? w : (w.Length == 0 ? DefaultWakeWord : w);
    }

    public static Dictionary<string, string> ParseEnv(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase)) line = line[7..].Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && ((val.StartsWith('"') && val.EndsWith('"')) || (val.StartsWith('\'') && val.EndsWith('\''))))
                val = val[1..^1];
            map[key] = val;
        }
        return map;
    }

    /// <summary>Updates or appends a single key in a .env file, keeping all other lines intact.</summary>
    public static void WriteValue(string path, string key, string value)
    {
        var cleanValue = value.Replace("\r", "").Replace("\n", "").Trim();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var prefix = key + "=";
        var updated = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key}={cleanValue}";
                updated = true;
                break;
            }
        }
        if (!updated)
        {
            if (lines.Count == 0)
            {
                lines.Add("# Stella local configuration (keep this file private — ignored by git)");
            }
            lines.Add($"{key}={cleanValue}");
        }
        var temp = path + ".tmp";
        File.WriteAllText(temp, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    public static string SaveApiKey(string apiKey, string? baseDir = null)
    {
        var path = SavePath(baseDir);
        WriteValue(path, KeyVar, apiKey);
        return path;
    }

    public static string SaveProvider(string provider, string? baseDir = null)
    {
        var normalized = string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase) ? "ollama" : "gemini";
        var path = SavePath(baseDir);
        WriteValue(path, ProviderVar, normalized);
        return path;
    }
}
