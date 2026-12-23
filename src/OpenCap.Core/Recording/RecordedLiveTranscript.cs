using System.Text.Json.Serialization;
using OpenCap.Core.Meetings;

namespace OpenCap.Core.Recording;

public sealed class RecordedLiveTranscript
{
    public int SchemaVersion { get; set; } = 1;
    public string Kind { get; set; } = "opencap_live_transcription";
    public string ModelId { get; set; } = "";
    public string ModelSha256 { get; set; } = "";
    public long? StartedUnixMs { get; set; }
    public long? FinishedUnixMs { get; set; }
    public string AudioSource { get; set; } = "";
    public string MediaFileName { get; set; } = "";
    public string MediaSha256 { get; set; } = "";
    public long MediaSizeBytes { get; set; }
    public string? RecordedMediaSha256 { get; set; }
    public MediaFingerprint? CaptureMetadataFingerprint { get; set; }
    public string InputIntegrity { get; set; } = "unverified";
    public int SampleRate { get; set; } = 48_000;
    public string TimingPrecision { get; set; } = "segment_estimate";
    public int RecognitionConfigurationVersion { get; set; }
    public string RequestedMode { get; set; } = "online";
    public string EffectiveMode { get; set; } = "online";
    public bool ReviewRequested { get; set; }
    public string ReviewEffective { get; set; } = "disabled";
    public long EndSample { get; set; }
    public long GapCount { get; set; }
    public long MissingFrames { get; set; }
    public long DroppedFrames { get; set; }
    public bool GapsTruncated { get; set; }
    public bool Complete { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public AudioGapRange[] Gaps { get; set; } = [];
    public RecordedLiveSegment[] Segments { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedLiveReviewRun? ReviewRun { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedLiveSentenceRun? SentenceRun { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedLiveOnlineRun? OnlineRun { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedOnlineSpeakers? OnlineSpeakers { get; set; }
}

public sealed class RecordedLiveSegment
{
    public long Id { get; set; }
    public long Revision { get; set; }
    public long StartSample { get; set; }
    public long EndSample { get; set; }
    public string Text { get; set; } = "";
    public bool Finalized { get; set; }
    public string State { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedLiveReview? Review { get; set; }
}

/// <summary>Evidence for the actual normalized PCM used by the streaming and review recognizers.</summary>
public sealed record RecordedLiveReview(string State, string OriginalText, string? RevisedText,
    string ModelId, string ModelSha256, string TokensSha256, string? Reason,
    long? PcmOffsetBytes, int? PcmSamples, string? PcmSha256,
    long? QueueMilliseconds, long? ProcessingMilliseconds, string? PcmFileName = null);

public sealed record RecordedLiveReviewFile(string FileName, string Sha256, long SizeBytes);
public sealed record RecordedLiveSentenceRun(string RequestedLanguage, string EffectiveLanguage,
    bool PunctuationRequested, string PunctuationEffective, string? PunctuationModelSha256,
    string TokensSha256, string VadSha256, bool FilesVerifiedAfterUse);
public sealed record RecordedLiveOnlineRun(bool PunctuationRequested, string PunctuationEffective,
    string? PunctuationModelSha256, bool FilesVerifiedAfterUse,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedHotwords = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? AcceptedHotwords = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SkippedHotwords = null);

public sealed record RecordedLiveReviewRun(string RequestedMode, string EffectiveMode, string? ModelId,
    string? ModelSha256, string? TokensSha256, bool PunctuationRequested, string PunctuationEffective,
    string? PunctuationModelSha256, string? PcmFileName, string? PcmSha256, long? PcmSizeBytes,
    bool FilesVerifiedAfterUse, string? Error, RecordedLiveReviewFile[]? PcmFiles = null, long? PcmQuotaBytes = null,
    string StreamingPunctuationEffective = "disabled", RecordedLiveReviewFile? RecoveryJournal = null,
    string? RecoveryDirectory = null, string? RequestedModelId = null, string RequestedLanguage = "auto",
    string? RecoveryPrefix = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(RecordedLiveTranscript))]
[JsonSerializable(typeof(RecordedOnlineSpeakers))]
public partial class RecordedLiveTranscriptJsonContext : JsonSerializerContext;
