namespace OpenCap.Core.Meetings;

public enum MeetingMediaStatus
{
    Available,
    PresentUnverified,
    Offline,
    Ambiguous,
    Invalid,
    NotRecorded
}

public enum MeetingMediaProvenance
{
    RegisteredSource,
    RegisteredCandidate,
    LegacySibling,
    LegacyTranscript
}

/// <summary>A file location, not proof that the current file matches the transcript.</summary>
public sealed record MeetingMediaReference(
    MeetingMediaStatus Status,
    string? Path,
    string? AssetId,
    MeetingMediaProvenance? Provenance,
    string? Issue);

public interface IMeetingMediaResolver
{
    Task<MeetingMediaReference> ResolveAsync(MeetingSnapshot meeting, CancellationToken cancellationToken = default);
}

public enum MediaVerificationStatus
{
    Verified,
    MissingFingerprint,
    Mismatch,
    SourceChanged,
    Unavailable,
    Invalid
}

/// <summary>Verification covers media bytes, not the selected audio stream.</summary>
public sealed record MediaVerification(MediaVerificationStatus Status, string Message);
public sealed record MediaFingerprint(string Sha256, long SizeBytes);

public interface IMeetingMediaVerifier
{
    Task<MediaVerification> VerifyAsync(MeetingSnapshot meeting, CancellationToken cancellationToken = default);
}

/// <param name="Index">The FFmpeg container stream index, including non-audio streams.</param>
public sealed record AudioStreamDescription(int Index, string Codec, int SampleRate, int Channels, bool IsDefault);
public sealed record AudioStreamInspection(IReadOnlyList<AudioStreamDescription> Streams, int? BestStreamIndex);

public interface IMediaAudioStreamReader
{
    AudioStreamInspection Inspect(Stream source, CancellationToken cancellationToken = default);
}

public enum MeetingAudioInspectionStatus { Inspected, Unavailable, Invalid, SourceChanged }

/// <summary>Describes the current file only; neither content nor the player's selected track is verified.</summary>
public sealed record MeetingAudioInspection(MeetingAudioInspectionStatus Status, ulong? RecordedStreamIndex,
    AudioStreamInspection? CurrentStreams, string Message);

public interface IMeetingAudioStreamInspector
{
    Task<MeetingAudioInspection> InspectAsync(MeetingSnapshot meeting, CancellationToken cancellationToken = default);
}

public sealed record MeetingPlaybackPreparation(bool Available, string? Path, string Message);
public sealed record PlaybackSegment(ulong Id, ulong StartMs, ulong EndMs, string Text, string Speaker, bool Confirmed)
{
    // The displayed label may combine several speakers. Keep their stable IDs separately
    // so filtering never has to infer identities by parsing that label.
    public IReadOnlyList<TranscriptSpeakerReference> Speakers { get; init; } = [];
    public TranscriptTimingEvidence Timing { get; init; } = TranscriptTimingEvidence.None;
}
public sealed record MeetingPlaybackRequest(string Title, string Path, string Message,
    IReadOnlyList<PlaybackSegment>? Segments = null, ulong? StartMs = null, string? TranscriptBasePath = null,
    bool TranscriptSyncAvailable = false);

public interface IMeetingPlaybackPreparer
{
    Task<MeetingPlaybackPreparation> PrepareAsync(MeetingSnapshot meeting, CancellationToken cancellationToken = default);
}
