using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>User preferences in %AppData%\Stella\settings.json. Never stores API keys or spoken words.</summary>
internal sealed class Settings
{
    /// <summary>True: risky steps ask first. False: nothing asks. Password fields and dangerous shell text stay refused in both.</summary>
    [JsonPropertyName("asks")] public bool Asks { get; set; } = true;
    /// <summary>The talk key: an id from <see cref="Desktop.TalkKeys"/>. Right Ctrl is the default.</summary>
    [JsonPropertyName("hotkey")] public string Hotkey { get; set; } = Desktop.DefaultTalkKey;
    /// <summary>The typed-box hotkey: an id from <see cref="Desktop.TypeCombos"/>.</summary>
    [JsonPropertyName("typeHotkey")] public string TypeHotkey { get; set; } = Desktop.TypeCombos[0].Id;
    /// <summary>The welcome window was closed with Done once.</summary>
    [JsonPropertyName("welcomed")] public bool Welcomed { get; set; }
    /// <summary>"base.en" or "small.en".</summary>
    [JsonPropertyName("speech")] public string Speech { get; set; } = "base.en";
    /// <summary>"parakeet" (default, recommended) or "whisper".</summary>
    [JsonPropertyName("engine")] public string Engine { get; set; } = "parakeet";
    /// <summary>The microphone's device id, or null for the Windows default.</summary>
    [JsonPropertyName("micDevice")] public string? MicDevice { get; set; }
    /// <summary>Hands-free wake-word mode toggle.</summary>
    [JsonPropertyName("handsFree")] public bool HandsFree { get; set; }
    /// <summary>Wake word phrase: "stella" (default) or "hey stella" (noisier rooms).</summary>
    [JsonPropertyName("wakeWord")] public string WakeWord { get; set; } = StellaConfig.DefaultWakeWord;
    /// <summary>RMS threshold for hands-free voice activity detection (0.005–0.12).</summary>
    [JsonPropertyName("vadThreshold")] public double VadThreshold { get; set; } = 0.025;
    /// <summary>Allow Stella to attach downscaled screenshots when needed for vision.</summary>
    [JsonPropertyName("lookAtPictures")] public bool LookAtPictures { get; set; } = true;
    /// <summary>Gemini is the only AI provider in Stella.</summary>
    [JsonPropertyName("model")] public ModelChoice Model { get; set; } = new(ModelKind.Gemini);

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Stella");
    public static string LocalFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stella");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public string HotkeyName => Desktop.Talk(Hotkey).Name;

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Options) is { } s)
            {
                if (!Desktop.TalkKeys.Any(k => k.Id == s.Hotkey)) s.Hotkey = Desktop.DefaultTalkKey;
                if (!Desktop.TypeCombos.Any(c => c.Id == s.TypeHotkey)) s.TypeHotkey = Desktop.TypeCombos[0].Id;
                if (s.Engine is not ("parakeet" or "whisper")) s.Engine = "parakeet";
                if (s.Speech is not ("base.en" or "small.en")) s.Speech = "base.en";
                s.WakeWord = StellaConfig.NormalizeWakeWord(s.WakeWord);
                s.VadThreshold = Math.Clamp(s.VadThreshold, 0.005, 0.12);
                s.Model = new ModelChoice(ModelKind.Gemini);
                return s;
            }
        }
        catch (Exception e) { Native.Log("settings", e); }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
            File.Move(temp, FilePath, true);
        }
        catch (Exception e) { Native.Log("save settings", e); }
    }
}
