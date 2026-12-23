using System.Runtime.InteropServices;
using OpenCap.Core.Meetings;

namespace OpenCap.Speech;

/// <summary>Extracts bounded embeddings only from speech with exactly one active speaker.</summary>
internal static class SpeakerVoiceprintExtractor
{
    internal static Dictionary<uint, SpeakerVoiceprint> Extract(ReadOnlySpan<float> samples, IReadOnlyList<SpeakerTurn> turns,
        IReadOnlyList<(long Start, long End)> gaps, string modelPath, string identity, int threads, CancellationToken token)
    {
        SpeakerSpeechRange[] gapRanges = gaps.Where(gap => gap.Start >= 0 && gap.End > gap.Start)
            .Select(gap => new SpeakerSpeechRange((ulong)gap.Start / 16,
                (ulong)gap.End / 16 + (gap.End % 16 == 0 ? 0UL : 1UL))).ToArray();
        IReadOnlyDictionary<uint, IReadOnlyList<SpeakerSpeechRange>> regions = SpeakerCleanSpeech.Find(turns, gapRanges, token);

        var prints = new Dictionary<uint, SpeakerVoiceprint>();
        using var extractor = new NativeSpeakerEmbeddingExtractor(modelPath, threads);
        foreach ((uint id, IReadOnlyList<SpeakerSpeechRange> ranges) in regions)
        {
            token.ThrowIfCancellationRequested();
            float[] voice = new float[16_000 * 8];
            try
            {
                int used = 0;
                foreach (SpeakerSpeechRange region in ranges.OrderByDescending(item => item.EndMs - item.StartMs))
                {
                    if (region.EndMs - region.StartMs <= 240) continue;
                    ulong start = Math.Min((ulong)samples.Length, (region.StartMs + 120) * 16);
                    ulong end = Math.Min((ulong)samples.Length, (region.EndMs - 120) * 16);
                    if (end <= start) continue;
                    ReadOnlySpan<float> part = samples.Slice((int)start, (int)(end - start));
                    double energy = 0;
                    bool finite = true;
                    foreach (float value in part) { if (!float.IsFinite(value)) { finite = false; break; } energy += (double)value * value; }
                    if (!finite || energy / part.Length < 0.000009) continue;
                    int count = Math.Min(part.Length, voice.Length - used);
                    part[..count].CopyTo(voice.AsSpan(used));
                    used += count;
                    if (used == voice.Length) break;
                }
                if (used < 16_000 * 3) continue;
                float[]? vector = extractor.Extract(voice.AsSpan(0, used));
                if (vector is not null && SpeakerVoiceprintMath.Normalize(vector))
                    prints[id] = new SpeakerVoiceprint(identity, vector, (ulong)used / 16);
            }
            finally { Array.Clear(voice); }
        }
        return prints;
    }
}

internal sealed unsafe partial class NativeSpeakerEmbeddingExtractor : IDisposable
{
    private const string Library = "sherpa-onnx-c-api";
    private nint _handle;
    [StructLayout(LayoutKind.Sequential)] private struct Config { public nint Model; public int Threads; public int Debug; public nint Provider; }

    public NativeSpeakerEmbeddingExtractor(string modelPath, int threads)
    {
        nint model = Marshal.StringToCoTaskMemUTF8(modelPath), provider = Marshal.StringToCoTaskMemUTF8("cpu");
        try
        {
            var config = new Config { Model = model, Threads = threads, Provider = provider };
            _handle = Create(&config);
            if (_handle == 0) throw new InvalidOperationException("无法创建声纹提取器。");
        }
        finally { Marshal.FreeCoTaskMem(model); Marshal.FreeCoTaskMem(provider); }
    }

    public float[]? Extract(ReadOnlySpan<float> samples)
    {
        nint stream = CreateStream(_handle);
        if (stream == 0) throw new InvalidOperationException("无法创建声纹音频流。");
        try
        {
            fixed (float* pointer = samples) AcceptWaveform(stream, 16_000, pointer, samples.Length);
            InputFinished(stream);
            if (IsReady(_handle, stream) == 0) return null;
            int dimension = GetDimension(_handle);
            if (dimension is < 1 or > 4096) throw new InvalidDataException("声纹维度无效。");
            nint data = Compute(_handle, stream);
            if (data == 0) throw new InvalidOperationException("声纹模型没有返回向量。");
            try { var result = new float[dimension]; Marshal.Copy(data, result, 0, dimension); return result; }
            finally { DestroyEmbedding(data); }
        }
        finally { DestroyStream(stream); }
    }

    public void Dispose() { if (_handle != 0) { Destroy(_handle); _handle = 0; } }
    [LibraryImport(Library, EntryPoint = "SherpaOnnxCreateSpeakerEmbeddingExtractor")] private static partial nint Create(Config* config);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxDestroySpeakerEmbeddingExtractor")] private static partial void Destroy(nint handle);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxSpeakerEmbeddingExtractorCreateStream")] private static partial nint CreateStream(nint handle);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxDestroyOnlineStream")] private static partial void DestroyStream(nint stream);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxOnlineStreamAcceptWaveform")] private static partial void AcceptWaveform(nint stream, int sampleRate, float* samples, int count);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxOnlineStreamInputFinished")] private static partial void InputFinished(nint stream);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxSpeakerEmbeddingExtractorIsReady")] private static partial int IsReady(nint handle, nint stream);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxSpeakerEmbeddingExtractorDim")] private static partial int GetDimension(nint handle);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding")] private static partial nint Compute(nint handle, nint stream);
    [LibraryImport(Library, EntryPoint = "SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding")] private static partial void DestroyEmbedding(nint embedding);
}
