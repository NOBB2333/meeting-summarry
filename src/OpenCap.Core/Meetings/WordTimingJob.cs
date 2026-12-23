using System.Text.Json;

namespace OpenCap.Core.Meetings;

public sealed record WordTimingSegmentResult(ulong SegmentId, ulong Revision, ulong StartMs, ulong EndMs,
    string TextSha256, JsonElement Observation, JsonElement? ValidatedMapping);

public sealed record WordTimingJobResult(string MediaPath, MediaFingerprint MediaFingerprint, int AudioStreamIndex,
    string SourceRunId, string AlignmentRunId, string ModelId, string ModelSha256, string RuntimeSha256,
    IReadOnlyList<WordTimingSegmentResult> Segments, JsonElement? UnassignedObservation = null);
