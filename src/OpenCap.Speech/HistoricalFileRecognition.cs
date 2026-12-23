using System.Text.Json;
using OpenCap.Core.Meetings;

namespace OpenCap.Speech;

/// <summary>A configuration may be reused only when every relevant setting and model is recorded.</summary>
public sealed record HistoricalFileRecognition(OfflineModelKind Kind, string ModelId, int AudioStreamIndex, FileRecognitionConfiguration Configuration)
{
    /// <summary>Show known legacy fields without treating incomplete metadata as a reproducible preset.</summary>
    public static string Describe(JsonElement? storedRun)
    {
        if (storedRun is not { ValueKind: JsonValueKind.Object } run) return "";
        static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "未记录"
            : value.Length <= 100 ? value : value[..100] + "…";
        int? index = run.TryGetProperty("input_audio", out JsonElement audio) && audio.ValueKind == JsonValueKind.Object
            ? Int(audio, "audio_stream_index") : null;
        return "历史记录：模型 " + Display(String(run, "model_id")) + "；语言请求 " + Display(String(run, "requested_language"))
            + "；标点 " + Display(String(run, "punctuation_effective")) + "；设备 " + Display(String(run, "provider"))
            + "；线程 " + (Int(run, "threads")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未记录")
            + "；音轨 " + (index?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未记录");
    }

    public static bool TryRead(JsonElement? storedRun, out HistoricalFileRecognition? preset, out string reason)
    {
        preset = null;
        reason = "原识别记录没有足够的参数和模型指纹；可以手动选择配置另存，但无法保证与原配置相同。";
        if (storedRun is not { ValueKind: JsonValueKind.Object } run || !Unique(run)
            || String(run, "backend") != "sherpa-onnx" || String(run, "runtime_version") != "1.13.8"
            || String(run, "application_version") != "4.0-dev" || String(run, "provider") != "cpu"
            || Int(run, "threads") != 1 || String(run, "input_kind") != "file"
            || String(run, "requested_hotwords") != "" || Bool(run, "revision_scheduled") != false
            || !run.TryGetProperty("configuration", out JsonElement config) || config.ValueKind != JsonValueKind.Object || !Unique(config)
            || !run.TryGetProperty("input_audio", out JsonElement audio) || audio.ValueKind != JsonValueKind.Object || !Unique(audio)
            || String(audio, "time_mapping") != "opencap4_resampled_discontinuities_v1"
            || Int(audio, "output_sample_rate") != 16_000 || Int(audio, "output_channels") != 1
            || Int(audio, "audio_stream_index") is not { } streamIndex || streamIndex < 0)
            return false;

        string? id = String(run, "model_id");
        OfflineModelKind? kind = null;
        foreach (OfflineModelKind candidate in Enum.GetValues<OfflineModelKind>())
            if (InstalledOfflineModelCatalog.Describe(candidate).ModelId == id) { kind = candidate; break; }
        if (kind is null) return false;
        OfflineModelIdentity identity = InstalledOfflineModelCatalog.Describe(kind.Value);
        string? language = String(config, "requested_language");
        bool? requested = Bool(config, "punctuation_requested");
        string? effective = String(config, "punctuation_effective");
        string? punctuationHash = String(config, "punctuation_model_sha256");
        if ((config.TryGetProperty("punctuation_model_sha256", out JsonElement hashValue)
                && hashValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            || (config.TryGetProperty("inverse_text_normalization", out JsonElement itnValue)
                && itnValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)))
            return false;
        bool senseVoice = OfflineModelRuntime.HasNativePunctuation(kind.Value);
        bool supportsLanguage = OfflineModelRuntime.SupportsLanguageHint(kind.Value);
        if (!SameHash(String(run, "model_sha256"), identity.Sha256)
            || !SameHash(String(config, "tokens_sha256"), identity.TokensSha256)
            || !SameHash(String(config, "vad_sha256"), OfflineModelValidation.VadSha256)
            || language is not ("auto" or "zh" or "en") || String(run, "requested_language") != language
            || requested is null || Bool(run, "punctuation_requested") != requested
            || String(run, "punctuation_effective") != effective
            || Float(config, "vad_threshold") != 0.5f || Float(config, "vad_min_silence_seconds") != 0.5f
            || Float(config, "vad_min_speech_seconds") != 0.25f || Float(config, "vad_max_speech_seconds") != 15f
            || Int(config, "vad_window_samples") != 512)
            return false;
        bool? itn = Bool(config, "inverse_text_normalization");
        string expectedEffectiveLanguage = supportsLanguage ? language : "model_default";
        if (String(config, "effective_language") != expectedEffectiveLanguage
            || (senseVoice && (itn != true || effective != "model_native" || punctuationHash is not null))
            || (!senseVoice && (itn is not null || (requested.Value
                ? effective != "ct_transformer" || !SameHash(punctuationHash, OfflinePunctuation.ModelHash)
                : effective != "disabled" || punctuationHash is not null))))
            return false;

        var recorded = new FileRecognitionConfiguration(language, expectedEffectiveLanguage, itn, requested.Value, effective!,
            punctuationHash?.ToLowerInvariant(), identity.TokensSha256, OfflineModelValidation.VadSha256, 0.5f, 0.5f, 0.25f, 15f, 512);
        preset = new HistoricalFileRecognition(kind.Value, identity.ModelId, streamIndex, recorded);
        reason = "原识别配置已载入；运行时会重新校验模型和媒体。";
        return true;
    }

    private static bool Unique(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject()) if (!names.Add(property.Name)) return false;
        return true;
    }
    private static string? String(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static bool? Bool(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement item) ? item.ValueKind switch
        { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
    private static int? Int(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement item) && item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out int result) ? result : null;
    private static float? Float(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement item) && item.ValueKind == JsonValueKind.Number
            && item.TryGetSingle(out float result) ? result : null;
    private static bool SameHash(string? first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
