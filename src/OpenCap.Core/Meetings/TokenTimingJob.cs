using System.Text.Json;

namespace OpenCap.Core.Meetings;

/// <summary>Second-pass observations are bound to the exact transcript snapshot and source media.</summary>
public sealed record TokenTimingSegmentResult(ulong SegmentId, ulong Revision, ulong StartMs, ulong EndMs,
    string TextSha256, JsonElement Observation, JsonElement? ValidatedMapping);

public sealed record TokenTimingJobResult(string MediaPath, MediaFingerprint MediaFingerprint, int AudioStreamIndex,
    string SourceRunId, string AlignmentRunId, string ModelId, string ModelSha256,
    IReadOnlyList<TokenTimingSegmentResult> Segments);
