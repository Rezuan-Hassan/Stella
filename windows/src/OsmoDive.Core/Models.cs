using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsmoDive.Core;

public enum ModelKind { Gemini, Ollama }

/// <summary>Saves the kind as "gemini" or "ollama".</summary>
public sealed class ModelKindConverter : JsonConverter<ModelKind>
{
    public override ModelKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        string.Equals(reader.GetString(), "ollama", StringComparison.OrdinalIgnoreCase) ? ModelKind.Ollama : ModelKind.Gemini;

    public override void Write(Utf8JsonWriter writer, ModelKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value == ModelKind.Ollama ? "ollama" : "gemini");
}

/// <summary>Stella's AI configuration factory (Gemini or local Ollama).</summary>
public sealed record ModelChoice
{
    [JsonPropertyName("kind"), JsonConverter(typeof(ModelKindConverter))] public ModelKind Kind { get; set; } = ModelKind.Gemini;

    public ModelChoice() { }
    public ModelChoice(ModelKind kind) { Kind = kind; }

    public static (IBrain Fast, IBrain Spare, IBrain Strong) Brains(StellaConfig config, IReadOnlyList<string> apps)
    {
        if (config.IsOllama)
        {
            var ollama = new OllamaSession(config.OllamaBaseUrl, config.OllamaModel, apps);
            return (ollama, ollama, ollama);
        }
        var fast = new GeminiSession(config.ApiKey, config.Model, config.FallbackModel, preferFallback: false, apps: apps);
        var strong = new GeminiSession(config.ApiKey, config.Model, config.FallbackModel, preferFallback: true, apps: apps);
        return (fast, fast, strong);
    }
}
