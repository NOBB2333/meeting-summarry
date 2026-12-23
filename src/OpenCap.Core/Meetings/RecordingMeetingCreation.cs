using System.Text.Json.Serialization;

namespace OpenCap.Core.Meetings;

/// <summary>A saved recording can enter the library without inventing a transcription run.</summary>
public sealed record RecordingMeetingCreationRequest(string Root, string SourcePath, long StartedUnixMs,
    long DurationMicroseconds, MediaFingerprint? ExpectedFingerprint = null, string? AudioMetadataPath = null,
    SeparateRecordingAudioEvidence? SeparateAudio = null);

/// <summary>Source and output fingerprints for a separately exported recording audio track.</summary>
public sealed record SeparateRecordingAudioEvidence(string Path, MediaFingerprint Fingerprint, MediaFingerprint SourceFingerprint,
    int SourceStreamIndex, string Codec, long Packets);

public sealed record RecordedSeparateAudio(string AssetId, string Path, MediaFingerprint Fingerprint,
    MediaFingerprint SourceFingerprint, int SourceStreamIndex, string Codec, long Packets);

public sealed class RecordingMeetingDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Kind { get; set; } = "opencap_recording_meeting";
    public string MeetingId { get; set; } = "";
    public string AssetId { get; set; } = "";
    public long StartedUnixMs { get; set; }
    public long DurationMicroseconds { get; set; }
    public MediaFingerprint Fingerprint { get; set; } = new("", 0);
    public RecordingMeetingStats Stats { get; set; } = new();
    public string? AudioMetadataAssetId { get; set; }
    public string? AudioMetadataPath { get; set; }
    public MediaFingerprint? AudioMetadataFingerprint { get; set; }
    public IncompleteAudioEvidenceReference? IncompleteAudioEvidence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordedSeparateAudio? SeparateAudio { get; set; }
}

public sealed class RecordingMeetingStats
{
    public string Output { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RecordingMeetingDocument))]
public partial class RecordingMeetingJsonContext : JsonSerializerContext;
