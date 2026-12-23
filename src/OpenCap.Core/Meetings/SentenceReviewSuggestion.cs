namespace OpenCap.Core.Meetings;

/// <summary>A provisional local second-pass result tied to one source sentence and media fingerprint.</summary>
public sealed record SentenceReviewSuggestion(TranscriptSegmentVersion Source, string Text, string ModelId, string ModelSha256,
    string MediaPath, MediaFingerprint MediaFingerprint, int AudioStreamIndex);
