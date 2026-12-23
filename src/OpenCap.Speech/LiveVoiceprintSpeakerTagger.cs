using System.Numerics;

namespace OpenCap.Speech;

/// <summary>
/// Lightweight real-time speaker identification using the ALREADY-INSTALLED Sherpa-ONNX CAM++ / ERes2Net model.
/// Keeps a bounded 20-second 16 kHz mono rolling audio buffer and runs online cosine centroid clustering
/// on each finalized utterance (~15-30 ms CPU, zero extra downloads, works without NeMo/Sortformer!).
/// </summary>
public sealed class LiveVoiceprintSpeakerTagger : IDisposable
{
    private const int SampleRate16k = 16_000;
    private const int RingCapacity = SampleRate16k * 20; // 20s (~1.28 MB)
    private const int MaxSpeakers = 12;

    private readonly object _gate = new();
    private readonly float[] _ring = new float[RingCapacity];
    private long _ringWriteTotal; // monotonic 16k sample count written
    private readonly List<SpeakerCentroid> _speakers = [];
    private readonly NativeSpeakerEmbeddingExtractor _extractor;
    private readonly float _threshold;
    private readonly string _prefix;
    private bool _disposed;

    private sealed class SpeakerCentroid(int id, float[] vector)
    {
        public int Id { get; } = id;
        public float[] Vector { get; } = vector;
        public int Count { get; set; } = 1;
    }

    public LiveVoiceprintSpeakerTagger(InstalledSpeakerModels model, float threshold = 0.56f, string prefix = "说话人 ")
    {
        string embPath = Path.Combine(model.Directory, model.EmbeddingFileName);
        if (!File.Exists(embPath))
            throw new FileNotFoundException("找不到声纹嵌入模型：" + model.EmbeddingFileName, embPath);
        _extractor = new NativeSpeakerEmbeddingExtractor(embPath, Math.Clamp(Environment.ProcessorCount, 1, 2));
        _threshold = Math.Clamp(threshold, 0.3f, 0.9f);
        _prefix = prefix;
    }

    /// <summary>Feeds 48 kHz interleaved stereo PCM (non-blocking, tiny 3:1 downsample into 16 kHz ring buffer).</summary>
    public void PushStereo48k(ReadOnlySpan<float> interleaved)
    {
        if (_disposed || interleaved.Length < 6) return;
        int frames = interleaved.Length / 2;
        lock (_gate)
        {
            for (int i = 0; i + 2 < frames; i += 3)
            {
                float mono = (interleaved[2 * i] + interleaved[2 * i + 1]
                            + interleaved[2 * (i + 1)] + interleaved[2 * (i + 1) + 1]
                            + interleaved[2 * (i + 2)] + interleaved[2 * (i + 2) + 1]) / 6f;
                int pos = (int)(_ringWriteTotal % RingCapacity);
                _ring[pos] = mono;
                _ringWriteTotal++;
            }
        }
    }

    /// <summary>Extracts voiceprint for the recent utterance [startSample48k, endSample48k] and assigns speaker label.</summary>
    public string? IdentifyUtterance(long startSample48k, long endSample48k)
    {
        if (_disposed) return null;
        long start16 = Math.Max(0, startSample48k / 3);
        long end16 = Math.Max(start16, endSample48k / 3);
        int desiredLen = (int)Math.Clamp(end16 - start16, 0, SampleRate16k * 6);
        if (desiredLen < SampleRate16k * 8 / 10) return null; // need >= 0.8s speech for stable voiceprint

        float[] slice;
        lock (_gate)
        {
            long availableEnd = _ringWriteTotal;
            long availableStart = Math.Max(0, availableEnd - RingCapacity);
            long s = Math.Clamp(start16, availableStart, availableEnd);
            long e = Math.Clamp(end16, s, availableEnd);
            int len = (int)Math.Min(e - s, SampleRate16k * 6);
            // If exact timeline drifted slightly from ring end, fall back to tail slice
            if (len < SampleRate16k * 8 / 10)
            {
                len = (int)Math.Min(desiredLen, Math.Min(availableEnd - availableStart, RingCapacity));
                s = availableEnd - len;
            }
            if (len < SampleRate16k * 8 / 10) return null;
            slice = new float[len];
            for (int i = 0; i < len; i++)
                slice[i] = _ring[(int)((s + i) % RingCapacity)];
        }

        // Ignore near-silence
        double energy = 0;
        foreach (float v in slice) energy += v * v;
        if (energy / slice.Length < 0.000015) return null;

        float[]? vec;
        lock (_gate)
        {
            if (_disposed) return null;
            vec = _extractor.Extract(slice);
        }
        if (vec is null || !Normalize(vec)) return null;

        lock (_gate)
        {
            SpeakerCentroid? best = null;
            float bestSim = -1f;
            foreach (SpeakerCentroid c in _speakers)
            {
                float sim = CosineNormalized(vec, c.Vector);
                if (sim > bestSim) { bestSim = sim; best = c; }
            }

            if (best is not null && bestSim >= _threshold)
            {
                // Weighted moving centroid update
                float weight = Math.Min(0.25f, 1f / (best.Count + 1));
                for (int i = 0; i < best.Vector.Length; i++)
                    best.Vector[i] = best.Vector[i] * (1f - weight) + vec[i] * weight;
                Normalize(best.Vector);
                best.Count++;
                return $"{_prefix}{best.Id}";
            }

            if (_speakers.Count < MaxSpeakers)
            {
                var created = new SpeakerCentroid(_speakers.Count + 1, vec);
                _speakers.Add(created);
                return $"{_prefix}{created.Id}";
            }

            return best is not null ? $"{_prefix}{best.Id}" : null;
        }
    }

    private static bool Normalize(float[] v)
    {
        float sum = 0;
        foreach (float x in v) { if (!float.IsFinite(x)) return false; sum += x * x; }
        if (sum <= 1e-10f) return false;
        float inv = 1f / MathF.Sqrt(sum);
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return true;
    }

    private static float CosineNormalized(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        float dot = 0;
        for (int i = 0; i < n; i++) dot += a[i] * b[i];
        return dot;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _extractor.Dispose();
        }
    }
}
