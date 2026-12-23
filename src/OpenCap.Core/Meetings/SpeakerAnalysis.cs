using System.Text.Json.Serialization;

namespace OpenCap.Core.Meetings;

public sealed record SpeakerTurn(ulong StartMs, ulong EndMs, uint Speaker);
/// <summary>A model-specific embedding extracted from independent, non-overlapping speech.</summary>
public sealed record SpeakerVoiceprint(string Model, float[] Vector, ulong VoicedMs);
public sealed record SpeakerVoiceProfile(string Id, string Name, IReadOnlyList<SpeakerVoiceprint> Samples);
public sealed record SpeakerAnalysisResult(string MediaPath, MediaFingerprint MediaFingerprint, int AudioStreamIndex,
    IReadOnlyList<SpeakerTurn> Turns, long GapCount, long GapSamples, double ProcessingSeconds,
    string SegmentationSha256, string EmbeddingSha256,
    IReadOnlyDictionary<uint, SpeakerVoiceprint>? Voiceprints = null, string? VoiceprintWarning = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SpeakerTurn[]))]
[JsonSerializable(typeof(SpeakerAnalysisResult))]
public partial class SpeakerAnalysisJsonContext : JsonSerializerContext;
