namespace OpenCap.Core.Meetings;

/// <summary>The parameters and verified auxiliary files actually used for a file ASR run.</summary>
public sealed record FileRecognitionConfiguration(
    string RequestedLanguage,
    string EffectiveLanguage,
    bool? InverseTextNormalization,
    bool PunctuationRequested,
    string PunctuationEffective,
    string? PunctuationModelSha256,
    string TokensSha256,
    string VadSha256,
    float VadThreshold,
    float VadMinSilenceSeconds,
    float VadMinSpeechSeconds,
    float VadMaxSpeechSeconds,
    int VadWindowSamples);

/// <summary>Verified Zipformer files, effective decoding and hotwords for a file run.</summary>
public sealed record OnlineFileRecognitionConfiguration(string ModelId, string EncoderSha256, string DecoderSha256,
    string JoinerSha256, string TokensSha256, string RequestedHotwords, string[] AcceptedHotwords, int SkippedHotwords,
    bool PunctuationRequested, string PunctuationEffective, string? PunctuationModelSha256,
    string DecodingMethod = "modified_beam_search", int MaxActivePaths = 4, float HotwordsScore = 3,
    float EndpointRule1Seconds = 2.4f, float EndpointRule2Seconds = 0.8f,
    float EndpointRule3Seconds = float.MaxValue, int FeedChunkSamples = 3200, string ModelingUnit = "cjkchar");

public sealed record OnlineModelFileHashes(string Encoder, string Decoder, string Joiner, string Tokens);

/// <summary>Fixed identities shared by the speech and storage layers; file names are platform-independent.</summary>
public static class OnlineModelFileRegistry
{
    public static OnlineModelFileHashes? For(string? modelId) => modelId switch
    {
        "sherpa-onnx-streaming-zipformer-zh-14M-2023-02-23" => new(
            "1c556ea57cec304e55ec4b72e52c1cc098bb01476ed7d90f3de939fe126487b1",
            "5ee0f03a2768ff1d5c83ef3a493243c7935d316cd41280037b14783a3467cc78",
            "a7cf9d82757bdcf786059454495a9ca95e4bd7347f72473fc08d794475c36169",
            "8b294db9045d6e5f94647f4c1eec1af4da143a75053c399611444b378ff966ac"),
        "sherpa-onnx-streaming-zipformer-multi-zh-hans-2023-12-12" => new(
            "1870fad66d2d7b0d9ea8045859ddd32621d505d363b3242a9de13183809751cb",
            "67d37eedeb20aca87ea41682849649c174601b45e3dbdf16c2170de7f3b4b89d",
            "7c00afc5450290d0e0df2bda461a20c6891110b9f111291396ed57559db8b4e9",
            "6722bd1585f46f84456b29c3550a343a3cc375b971645773c02ed8e0b4e2405c"),
        "sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30" => new(
            "5ac51e27981bb4dab01bb9be4958453ba50c3b61c063ddda0eab23fd3671aa4f",
            "06522ad63cec0fdf6809f4e1db9bb4f7d710c34582e3b35db62ac60eccafac7e",
            "b34584dc6f561089e1d747fedebb3765f2caa72c927ef54d7ca55e5ae40a814b",
            "6193c7ea1c96d0d9a1e9652789b40d13a8a913b434a5451e93158f5a09fd6652"),
        _ => null
    };
}

public static class OnlineFileRecognitionValidation
{
    public static bool IsValid(OnlineFileRecognitionConfiguration? config, string? modelId, string? modelHash, bool nativePunctuation)
    {
        if (config is null || nativePunctuation || config.ModelId != modelId || OnlineModelFileRegistry.For(config.ModelId) is not { } known
            || config.RequestedHotwords is null || config.RequestedHotwords.Length > 4096 || config.RequestedHotwords.Contains('\0', StringComparison.Ordinal)
            || config.AcceptedHotwords is null || config.AcceptedHotwords.Length > 50 || config.SkippedHotwords < 0) return false;
        static bool Equal(string? actual, string expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
        bool punctuation = config.PunctuationRequested
            ? config.PunctuationEffective == "ct_transformer"
                && Equal(config.PunctuationModelSha256, "65a3fb9f5ad7bfb96bf69e0dc4481df97f6ee60513c1d94ce981ba6effd524b1")
            : config.PunctuationEffective == "disabled" && config.PunctuationModelSha256 is null;
        if (!Equal(modelHash, known.Encoder) || !Equal(config.EncoderSha256, known.Encoder)
            || !Equal(config.DecoderSha256, known.Decoder) || !Equal(config.JoinerSha256, known.Joiner)
            || !Equal(config.TokensSha256, known.Tokens) || !punctuation
            || config.DecodingMethod != "modified_beam_search" || config.MaxActivePaths != 4 || config.HotwordsScore != 3
            || config.EndpointRule1Seconds != 2.4f || config.EndpointRule2Seconds != 0.8f
            || config.EndpointRule3Seconds != float.MaxValue || config.FeedChunkSamples != 3200 || config.ModelingUnit != "cjkchar") return false;
        try { _ = new System.Text.UTF8Encoding(false, true).GetByteCount(config.RequestedHotwords); }
        catch (System.Text.EncoderFallbackException) { return false; }
        string[] words = config.RequestedHotwords.Split([',', '，', ';', '；', '\n', ' '],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (config.SkippedHotwords != words.Length - config.AcceptedHotwords.Length) return false;
        int position = 0, limit = Math.Min(50, words.Length);
        foreach (string? accepted in config.AcceptedHotwords)
        {
            if (string.IsNullOrEmpty(accepted) || accepted.Length > 128 || accepted.Contains('/', StringComparison.Ordinal)
                || accepted.StartsWith(':') || accepted.Any(char.IsWhiteSpace)) return false;
            while (position < limit && !string.Equals(words[position], accepted, StringComparison.Ordinal)) position++;
            if (position == limit) return false;
            position++;
        }
        return true;
    }
}
