namespace OpenCap.Core.Meetings;

public enum TranscriptExportFormat { Text, SubRip, Markdown, Json, Word }

/// <summary>Times are milliseconds on the media timeline, not word-level alignment.</summary>
public sealed record TranscriptExportSegment(long StartMs, long EndMs, string Text, bool TimelineAnchored,
    string Speaker = "", bool Confirmed = true, SentenceReview? Review = null);

public sealed record TranscriptSegmentVersion(ulong Id, ulong Revision, ulong StartMs, ulong EndMs, string Text);
