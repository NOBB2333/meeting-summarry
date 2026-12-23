using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>A short-file interop probe, not the production file transcription pipeline.</summary>
public static class SenseVoiceProbe
{
    public static string Recognize(string modelDirectory, string wavePath)
    {
        string model = Path.Combine(modelDirectory, "model.int8.onnx");
        string tokens = Path.Combine(modelDirectory, "tokens.txt");
        if (OfflineModelValidation.Verify(modelDirectory, includeVad: false) != OfflineModelKind.SenseVoice)
            throw new InvalidDataException("此探针只接受 SenseVoice 模型。");
        if (!File.Exists(wavePath)) throw new FileNotFoundException("缺少音频文件", wavePath);
        if (new FileInfo(wavePath).Length > 8 * 1024 * 1024)
            throw new InvalidDataException("互操作测试只接受短 WAV 文件。 ");

        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Tokens = tokens;
        config.ModelConfig.NumThreads = 1;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.SenseVoice.Model = model;
        config.ModelConfig.SenseVoice.Language = "auto";
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        float[] samples = PcmWaveReader.Read16KhzMono(wavePath);
        using var recognizer = new OfflineRecognizer(config);
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(16000, samples);
        recognizer.Decode(stream);
        return stream.Result.Text;
    }
}
