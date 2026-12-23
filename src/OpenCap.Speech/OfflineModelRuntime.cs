using SherpaOnnx;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

/// <summary>Single builder for all Sherpa-ONNX offline recognizers so model variants stay uniform.</summary>
internal static class OfflineModelRuntime
{
    internal static bool HasNativePunctuation(OfflineModelKind kind)
        => kind is OfflineModelKind.SenseVoice or OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.FunAsrNano;

    internal static bool SupportsLanguageHint(OfflineModelKind kind)
        => kind is OfflineModelKind.SenseVoice or OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.FunAsrNano;

    internal static string PrimaryWeightPath(string directory, OfflineModelKind kind) => kind switch
    {
        OfflineModelKind.SenseVoice or OfflineModelKind.ParaformerSmall or OfflineModelKind.ParaformerLarge
            or OfflineModelKind.FireRedAsr2Ctc
            => Path.Combine(directory, "model.int8.onnx"),
        OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.ParaformerLargeFp32
            => Path.Combine(directory, "model.onnx"),
        OfflineModelKind.FireRedAsrLarge or OfflineModelKind.FireRedAsr2
            => Path.Combine(directory, "encoder.int8.onnx"),
        OfflineModelKind.FunAsrNano
            => Path.Combine(directory, "encoder_adaptor.int8.onnx"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string? TokensPath(string directory, OfflineModelKind kind) => kind switch
    {
        OfflineModelKind.FunAsrNano => ResolveFunAsrTokenizer(directory),
        _ => Path.Combine(directory, "tokens.txt")
    };

    internal static int ResolveThreads(OfflineModelKind kind, int? requestedThreads, bool strictSingleThread)
    {
        if (strictSingleThread) return 1;
        if (requestedThreads is > 0 and <= 16) return requestedThreads.Value;
        return kind switch
        {
            OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.ParaformerLargeFp32
                or OfflineModelKind.FireRedAsrLarge or OfflineModelKind.FireRedAsr2
                or OfflineModelKind.FireRedAsr2Ctc or OfflineModelKind.FunAsrNano
                => Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
            _ => Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
        };
    }

    internal static OfflineRecognizerConfig CreateConfig(string directory, OfflineModelKind kind, string language,
        int threads, string hotwords = "")
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        string primary = PrimaryWeightPath(directory, kind);
        switch (kind)
        {
            case OfflineModelKind.SenseVoice:
            case OfflineModelKind.SenseVoiceFp32:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.SenseVoice.Model = primary;
                config.ModelConfig.SenseVoice.Language = language;
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                break;
            case OfflineModelKind.ParaformerSmall:
            case OfflineModelKind.ParaformerLarge:
            case OfflineModelKind.ParaformerLargeFp32:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.Paraformer.Model = primary;
                break;
            case OfflineModelKind.FireRedAsrLarge:
            case OfflineModelKind.FireRedAsr2:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.FireRedAsr.Encoder = primary;
                config.ModelConfig.FireRedAsr.Decoder = Path.Combine(directory, "decoder.int8.onnx");
                break;
            case OfflineModelKind.FireRedAsr2Ctc:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.FireRedAsrCtc.Model = primary;
                break;
            case OfflineModelKind.FunAsrNano:
                config.ModelConfig.FunAsrNano.EncoderAdaptor = primary;
                config.ModelConfig.FunAsrNano.LLM = Path.Combine(directory, "llm.int8.onnx");
                config.ModelConfig.FunAsrNano.Embedding = Path.Combine(directory, "embedding.int8.onnx");
                config.ModelConfig.FunAsrNano.Tokenizer = ResolveFunAsrTokenizer(directory);
                config.ModelConfig.FunAsrNano.Language = language == "auto" ? "中文" : language == "zh" ? "中文" : "英文";
                config.ModelConfig.FunAsrNano.Itn = 1;
                if (!string.IsNullOrWhiteSpace(hotwords)) config.ModelConfig.FunAsrNano.Hotwords = hotwords.Trim();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return config;
    }

    internal static (ReadOnlyMediaSession Primary, ReadOnlyMediaSession? Tokens) OpenTrackedFiles(string directory, OfflineModelKind kind)
    {
        var primary = ReadOnlyMediaFile.OpenSession(PrimaryWeightPath(directory, kind));
        try
        {
            string tokens = Path.Combine(directory, "tokens.txt");
            ReadOnlyMediaSession? tokenSession = kind != OfflineModelKind.FunAsrNano && File.Exists(tokens)
                ? ReadOnlyMediaFile.OpenSession(tokens) : null;
            return (primary, tokenSession);
        }
        catch { primary.Dispose(); throw; }
    }

    private static string ResolveFunAsrTokenizer(string directory)
    {
        string nested = Path.Combine(directory, "Qwen3-0.6B");
        if (Directory.Exists(nested)) return nested;
        string tokenizer = Path.Combine(directory, "tokenizer");
        return Directory.Exists(tokenizer) ? tokenizer : directory;
    }
}
