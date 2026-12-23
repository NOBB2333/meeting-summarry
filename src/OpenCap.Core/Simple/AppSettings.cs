using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

/// <summary>Named AI provider/model profile so users can switch between DeepSeek, OpenAI, Claude, Ollama, etc.</summary>
public sealed class AiProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "默认配置";
    public string Protocol { get; set; } = "Anthropic"; // Anthropic | OpenAI
    public string BaseUrl { get; set; } = "https://api.deepseek.com/anthropic/v1";
    public string Model { get; set; } = "deepseek-chat";
    public string ApiKey { get; set; } = "";
    public List<string> CachedModels { get; set; } = [];
}

/// <summary>Single clean settings.json for OpenCap 5 — no legacy migration layers.</summary>
public sealed class AppSettings
{
    public string LibraryDir { get; set; } = DefaultLibraryDir;
    public string ModelDir { get; set; } = DefaultModelDir;
    public string Theme { get; set; } = "light"; // light | dark
    public int Fps { get; set; } = 15;
    public string QualityPreset { get; set; } = "balanced"; // compact | balanced | quality
    public bool IncludeSystemAudio { get; set; } = true;
    public bool IncludeMicrophone { get; set; } = true;
    public string SystemAudioDeviceId { get; set; } = "";
    public string MicrophoneDeviceId { get; set; } = "";
    public bool ShowPreview { get; set; } = true;
    public bool ExcludeAppFromCapture { get; set; } = true;
    public bool IncludeCursor { get; set; } = true;
    public bool MicrophoneDenoise { get; set; } = true;
    public float SystemAudioGain { get; set; } = 1.0f;
    public string VideoEncoderPreference { get; set; } = "automatic"; // automatic | hardware | software
    public bool SaveSeparateAudio { get; set; } = false;
    public string HotkeyRecord { get; set; } = "Ctrl+Alt+F9";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+F10";
    public string AsrMode { get; set; } = "sentence"; // off | sentence (SenseVoice VAD, default!) | fast | balanced | offline
    public bool EnableLivePunctuation { get; set; } = true;
    public bool EnableLiveSpeakerTag { get; set; } = true;
    public bool EnableAnlmdnDenoise { get; set; } = true;
    public bool AutoAiCorrectionAfterStop { get; set; } = false;
    public string OfflineModelDir { get; set; } = "";
    public string OnlineModelDir { get; set; } = "";
    public string ReviewModelDir { get; set; } = "";
    public string SpeakerModelDir { get; set; } = "";
    public string AiProtocol { get; set; } = "Anthropic"; // legacy fallback synced with active profile
    public string AiBaseUrl { get; set; } = "https://api.deepseek.com/anthropic/v1";
    public string AiModel { get; set; } = "deepseek-chat";
    public string AiApiKey { get; set; } = "";
    public string AiTemplate { get; set; } = "";
    public List<AiProfile> AiProfiles { get; set; } = [];
    public string ActiveAiProfileId { get; set; } = "";
    public string Hotwords { get; set; } = "录屏,语音转录,会议纪要,实时字幕";

    public AiProfile EnsureActiveAiProfile()
    {
        if (AiProfiles.Count == 0)
        {
            var initial = new AiProfile
            {
                Id = "default",
                Name = GuessProfileName(AiBaseUrl, AiModel),
                Protocol = string.IsNullOrWhiteSpace(AiProtocol) ? "Anthropic" : AiProtocol,
                BaseUrl = string.IsNullOrWhiteSpace(AiBaseUrl) ? "https://api.deepseek.com/anthropic/v1" : AiBaseUrl,
                Model = string.IsNullOrWhiteSpace(AiModel) ? "deepseek-chat" : AiModel,
                ApiKey = AiApiKey ?? ""
            };
            AiProfiles.Add(initial);
            ActiveAiProfileId = initial.Id;
        }
        AiProfile active = AiProfiles.FirstOrDefault(p => p.Id == ActiveAiProfileId) ?? AiProfiles[0];
        ActiveAiProfileId = active.Id;
        SyncLegacyAiFields(active);
        return active;
    }

    public void SyncLegacyAiFields(AiProfile active)
    {
        ActiveAiProfileId = active.Id;
        AiProtocol = active.Protocol;
        AiBaseUrl = active.BaseUrl;
        AiModel = active.Model;
        AiApiKey = active.ApiKey;
    }

    private static string GuessProfileName(string baseUrl, string model)
    {
        if (baseUrl.Contains("deepseek", StringComparison.OrdinalIgnoreCase)) return "DeepSeek";
        if (baseUrl.Contains("openai", StringComparison.OrdinalIgnoreCase)) return "OpenAI";
        if (baseUrl.Contains("anthropic", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (baseUrl.Contains("127.0.0.1") || baseUrl.Contains("localhost")) return "本地模型";
        return string.IsNullOrWhiteSpace(model) ? "默认 AI" : model;
    }

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenCap");

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public static string DefaultLibraryDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "OpenCap Meetings");

    public static string DefaultModelDir
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
            string local = Path.Combine(AppContext.BaseDirectory, "models");
            if (Directory.Exists(local)) return local;
            // Check repository release/OpenCap/models during local dev
            string probe = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            for (int i = 0; i < 10; i++)
            {
                string candidate = Path.Combine(probe, "release", "OpenCap", "models");
                if (Directory.Exists(candidate)) return candidate;
                string? parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || parent == probe) break;
                probe = parent;
            }
            return Path.Combine(SettingsDirectory, "models");
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static AppSettings Load(string? path = null)
    {
        string target = path ?? SettingsPath;
        try
        {
            if (File.Exists(target))
            {
                string json = File.ReadAllText(target);
                AppSettings? loaded = JsonSerializer.Deserialize(json, SimpleJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    bool modelDirMissingOrEmpty = string.IsNullOrWhiteSpace(loaded.ModelDir)
                        || !Directory.Exists(loaded.ModelDir)
                        || !Directory.EnumerateFileSystemEntries(loaded.ModelDir).Any();
                    if (modelDirMissingOrEmpty && Directory.Exists(DefaultModelDir))
                        loaded.ModelDir = DefaultModelDir;
                    if (string.IsNullOrWhiteSpace(loaded.LibraryDir))
                        loaded.LibraryDir = DefaultLibraryDir;
                    loaded.EnsureActiveAiProfile();
                    return loaded;
                }
            }
        }
        catch { /* fallback cleanly to defaults */ }
        var fresh = new AppSettings();
        fresh.EnsureActiveAiProfile();
        return fresh;
    }

    public void Save(string? path = null)
    {
        string target = path ?? SettingsPath;
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = target + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SimpleJsonContext.Default.AppSettings));
        File.Move(tmp, target, overwrite: true);
    }
}
