using OpenCap.Core.Recording;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Meetings;

/// <summary>Evidence required to save a completed file transcription as a new meeting.</summary>
public sealed record FileMeetingCreationRequest(
    string Root,
    string SourcePath,
    string Title,
    MediaFingerprint SourceFingerprint,
    string ModelId,
    string ModelSha256,
    bool ModelHasNativePunctuation,
    int AudioStreamIndex,
    int DecodedSampleRate,
    int DecodedChannels,
    bool ContainerOriginKnown,
    int TimeDiscontinuities,
    long StartedUnixMs,
    long FinishedUnixMs,
    IReadOnlyList<TranscriptExportSegment> Segments,
    string InputKind = "file",
    IReadOnlyList<TranscriptGap>? Gaps = null,
    bool GapsTruncated = false,
    bool Cancelled = false,
    bool RecognitionIncomplete = false,
    string? RecognitionError = null,
    LiveRecognitionSource? LiveSource = null,
    RecordedOnlineSpeakers? OnlineSpeakers = null,
    IncompleteAudioEvidenceReference? IncompleteAudioEvidence = null,
    FileRecognitionConfiguration? Configuration = null,
    LiveRecognitionConfiguration? LiveConfiguration = null,
    OnlineFileRecognitionConfiguration? OnlineFileConfiguration = null,
    SeparateRecordingAudioEvidence? SeparateAudio = null);

public sealed record LiveRecognitionConfiguration(string RequestedMode, string EffectiveMode, bool ReviewRequested,
    string ReviewEffective, RecordedLiveReviewRun? Review, RecordedLiveSentenceRun? Sentence, RecordedLiveOnlineRun? Online = null);

/// <summary>Fingerprint-bound provenance for an incomplete recovered audio source.</summary>
public sealed record IncompleteAudioEvidenceReference(string Path, MediaFingerprint Fingerprint,
    string TimelineMediaSha256, bool TimelineRangesCommitted);

public sealed record TranscriptGap(long StartMs, long EndMs);

/// <summary>Provenance for audio recognized separately from the combined playback media.</summary>
public sealed record LiveRecognitionSource(string AudioPath, MediaFingerprint AudioFingerprint,
    string TranscriptPath, MediaFingerprint TranscriptFingerprint, string AudioSource, long OffsetMilliseconds,
    string? MetadataPath = null, MediaFingerprint? MetadataFingerprint = null,
    string? VideoLinkPath = null, MediaFingerprint? VideoLinkFingerprint = null);

public sealed record FileMeetingCreationResult(string BasePath, string MeetingId, bool Complete, string? DurabilityWarning = null);

/// <summary>Immutable evidence identifying a recording-only meeting before a long transcription starts.</summary>
public sealed record RecordingTranscriptionTarget(string BasePath, string MeetingId, string AssetId, string SourcePath,
    MediaFingerprint SourceFingerprint, MediaFingerprint ManifestFingerprint, MediaFingerprint RecordingFingerprint);

public interface IFileMeetingCreator
{
    Task<FileMeetingCreationResult> CreateAsync(FileMeetingCreationRequest request, CancellationToken cancellationToken = default);
}

public sealed class RecordedAudioInput
{
    public int AudioStreamIndex { get; set; }
    public int DecodedSampleRate { get; set; }
    public int DecodedChannels { get; set; }
    public int OutputSampleRate { get; set; } = 16000;
    public int OutputChannels { get; set; } = 1;
    public bool ContainerOriginKnown { get; set; }
    public string TimeMapping { get; set; } = "opencap4_resampled_discontinuities_v1";
    public int Discontinuities { get; set; }
}

public sealed class RecordedTranscriptionRun
{
    public string RunId { get; set; } = "";
    public long StartedUnixMs { get; set; }
    public long FinishedUnixMs { get; set; }
    public string ApplicationVersion { get; set; } = "4.0-dev";
    public string Backend { get; set; } = "sherpa-onnx";
    public string RuntimeVersion { get; set; } = "1.13.8";
    public string ModelId { get; set; } = "";
    public string ModelSha256 { get; set; } = "";
    public string Provider { get; set; } = "cpu";
    public int Threads { get; set; } = 1;
    public string RequestedLanguage { get; set; } = "auto";
    public string RequestedHotwords { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AcceptedHotwords { get; set; }
    public bool PunctuationRequested { get; set; }
    public string PunctuationEffective { get; set; } = "disabled";
    public bool RevisionScheduled { get; set; }
    public string InputKind { get; set; } = "file";
    public bool InputGapsTruncated { get; set; }
    public string TimingPrecision { get; set; } = "vad_segment";
    public bool RecognitionIncomplete { get; set; }
    public string? RecognitionError { get; set; }
    public string State { get; set; } = "partial";
    public string MeetingId { get; set; } = "";
    public string InputAssetId { get; set; } = "";
    public string InputIntegrity { get; set; } = "hash_matched_before_and_after";
    public IncompleteAudioEvidenceReference? IncompleteAudioEvidence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileRecognitionConfiguration? Configuration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LiveRecognitionConfiguration? LiveConfiguration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OnlineFileRecognitionConfiguration? OnlineFileConfiguration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedSeparateAudio? SeparateAudio { get; set; }
    public MediaFingerprint InputMediaFingerprint { get; set; } = new("", 0);
    public RecordedAudioInput InputAudio { get; set; } = new();
    public RecordedLiveInput? LiveInput { get; set; }
}

public sealed class RecordedLiveInput
{
    public string AudioAssetId { get; set; } = "";
    public MediaFingerprint AudioFingerprint { get; set; } = new("", 0);
    public string TranscriptAssetId { get; set; } = "";
    public string TranscriptPath { get; set; } = "";
    public MediaFingerprint TranscriptFingerprint { get; set; } = new("", 0);
    public string AudioSource { get; set; } = "";
    public long OffsetMilliseconds { get; set; }
    public string? MetadataAssetId { get; set; }
    public string? MetadataPath { get; set; }
    public MediaFingerprint? MetadataFingerprint { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VideoLinkAssetId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VideoLinkPath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MediaFingerprint? VideoLinkFingerprint { get; set; }
}
