using System.Text.Json;
using OpenCap.Core.Meetings;

namespace OpenCap.Speech;

/// <summary>Reuses a Zipformer file run only when its complete effective configuration is recorded.</summary>
public sealed record HistoricalOnlineFileRecognition(string ModelId, int AudioStreamIndex, OnlineFileRecognitionConfiguration Configuration)
{
    public static bool TryRead(JsonElement? storedRun, out HistoricalOnlineFileRecognition? preset)
    {
        preset = null;
        if (storedRun is not { ValueKind: JsonValueKind.Object } run || !Unique(run)
            || String(run, "backend") != "sherpa-onnx" || String(run, "runtime_version") != "1.13.8"
            || String(run, "application_version") != "4.0-dev" || String(run, "provider") != "cpu"
            || Int(run, "threads") != 1 || String(run, "input_kind") != "file" || String(run, "timing_precision") != "segment_estimate"
            || String(run, "requested_language") != "model_default" || Bool(run, "revision_scheduled") != false
            || !run.TryGetProperty("online_file_configuration", out JsonElement config) || config.ValueKind != JsonValueKind.Object || !Unique(config)
            || !run.TryGetProperty("input_audio", out JsonElement audio) || audio.ValueKind != JsonValueKind.Object || !Unique(audio)
            || String(audio, "time_mapping") != "opencap4_resampled_discontinuities_v1"
            || Int(audio, "output_sample_rate") != 16_000 || Int(audio, "output_channels") != 1
            || Int(audio, "audio_stream_index") is not { } streamIndex || streamIndex < 0) return false;
        string[] required = ["model_id", "encoder_sha256", "decoder_sha256", "joiner_sha256", "tokens_sha256",
            "requested_hotwords", "accepted_hotwords", "skipped_hotwords", "punctuation_requested", "punctuation_effective",
            "decoding_method", "max_active_paths", "hotwords_score", "endpoint_rule1_seconds", "endpoint_rule2_seconds",
            "endpoint_rule3_seconds", "feed_chunk_samples", "modeling_unit"];
        if (required.Any(name => !config.TryGetProperty(name, out _))) return false;
        try
        {
            OnlineFileRecognitionConfiguration? actual = JsonSerializer.Deserialize(config, MeetingJsonContext.Default.OnlineFileRecognitionConfiguration);
            string? modelId = String(run, "model_id"), modelHash = String(run, "model_sha256");
            if (actual is null || !OnlineFileRecognitionValidation.IsValid(actual, modelId, modelHash, nativePunctuation: false)
                || String(run, "requested_hotwords") != actual.RequestedHotwords
                || Bool(run, "punctuation_requested") != actual.PunctuationRequested
                || String(run, "punctuation_effective") != actual.PunctuationEffective) return false;
            if (run.TryGetProperty("accepted_hotwords", out JsonElement accepted))
            {
                if (accepted.ValueKind != JsonValueKind.Array || accepted.GetArrayLength() != actual.AcceptedHotwords.Length) return false;
                int position = 0;
                foreach (JsonElement value in accepted.EnumerateArray())
                    if (value.ValueKind != JsonValueKind.String
                        || !string.Equals(value.GetString(), actual.AcceptedHotwords[position++], StringComparison.Ordinal)) return false;
            }
            preset = new HistoricalOnlineFileRecognition(actual.ModelId, streamIndex, actual);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException or ArgumentException)
        { return false; }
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
}
