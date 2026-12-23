using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

/// <summary>A recording whose device changes cannot all be mapped onto one verified sample clock.</summary>
public interface ISegmentedAudioRecordingSession : IAudioRecordingSession
{
    /// <summary>The retained journal directory, including after an interrupted or cancelled finalization.</summary>
    string SegmentJournalPath { get; }
    /// <summary>True after at least one device boundary of unknown duration.</summary>
    bool HasUnknownBoundary { get; }
}

/// <summary>Configuration supplied to a capture API; it does not assert the actual sampled endpoint.</summary>
public interface IConfiguredAudioDeviceSource
{
    string? ConfiguredDeviceId { get; }
}

/// <summary>Persisted facts about one independently encoded audio fragment.</summary>
public sealed class AudioSegmentRecord
{
    public int Index { get; set; }
    public string Source { get; set; } = "input";
    public string TargetFileName { get; set; } = "";
    public string FragmentFileName { get; set; } = "";
    public string? RequestedDeviceId { get; set; }
    public string? ConfiguredDeviceId { get; set; }
    /// <summary>Last endpoint reported by the platform, not a claim that it was the only endpoint in the file.</summary>
    public string? ActualDeviceId { get; set; }
    public string? ActualDeviceName { get; set; }
    /// <summary>Wall time when the journal registered the writer, not a sample timestamp.</summary>
    public long RegisteredUnixMs { get; set; }
    public long? StartedUnixMs { get; set; }
    public long? FinishedUnixMs { get; set; }
    /// <summary>Segment origin on the reported clock; pause adjustment may have been applied.</summary>
    public long? HostOriginMicroseconds { get; set; }
    public string? ClockDomain { get; set; }
    public bool? HasPause { get; set; }
    public string? PauseTimelineId { get; set; }
    public long? CapturedFrames { get; set; }
    public long? OutputFrames { get; set; }
    public bool? UpstreamContinuityKnown { get; set; }
    public bool Completed { get; set; }
    public bool Saved { get; set; }
    public string? FragmentSha256 { get; set; }
    public long? FragmentSizeBytes { get; set; }
    public string? MediaSha256 { get; set; }
    public long? MediaSizeBytes { get; set; }
    public string? EvidenceSha256 { get; set; }
    public long? EvidenceSizeBytes { get; set; }
    public string? Message { get; set; }
    /// <summary>No duration or sample offset is implied by this boundary.</summary>
    public bool UnknownBoundaryBefore { get; set; }
}

/// <summary>Immutable-snapshot contents of a recoverable segmented recording journal.</summary>
public sealed class SegmentedAudioManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string SessionId { get; set; } = "";
    public int Revision { get; set; }
    public long CreatedUnixMs { get; set; }
    public string State { get; set; } = "recording";
    public List<AudioSegmentRecord> Segments { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(SegmentedAudioManifest))]
public partial class SegmentedAudioManifestJsonContext : JsonSerializerContext;
