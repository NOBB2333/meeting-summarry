using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

/// <summary>A recorder whose capture can be stopped and started again with a fresh output.</summary>
public interface IRestartableScreenRecorder { }

/// <summary>One independently captured portion. No timing relationship to another portion is implied.</summary>
public sealed class ScreenSegmentRecord
{
    public int Index { get; set; }
    public string TargetFileName { get; set; } = "";
    public string? StagingName { get; set; }
    public string TargetId { get; set; } = "";
    public string TargetLabel { get; set; } = "";
    public int TargetWidth { get; set; }
    public int TargetHeight { get; set; }
    public ScreenRecordingRegion? Region { get; set; }
    public bool SystemAudio { get; set; }
    public bool Microphone { get; set; }
    public string? RequestedSystemDevice { get; set; }
    public string? RequestedMicrophoneDevice { get; set; }
    public string? ActualSystemDevice { get; set; }
    public string? ActualMicrophoneDevice { get; set; }
    public string? ClockDomain { get; set; }
    public string? LiveSource { get; set; }
    public long RegisteredUnixMs { get; set; }
    public long? FinishedUnixMs { get; set; }
    public bool UnknownBoundaryBefore { get; set; }
    public bool Completed { get; set; }
    public bool Saved { get; set; }
    public bool IncludesAudio { get; set; }
    public List<ScreenBlackoutInterval> BlackoutIntervals { get; set; } = [];
    public long? UnclosedBlackoutStartMicroseconds { get; set; }
    public long? VideoOriginMicroseconds { get; set; }
    public long? AudioOriginMicroseconds { get; set; }
    public string? VideoPauseTimelineId { get; set; }
    public string? VideoSourceRelativePath { get; set; }
    public string? VideoSourceSha256 { get; set; }
    public long? VideoSourceSizeBytes { get; set; }
    public string? AudioPauseTimelineId { get; set; }
    public long? AudioFrames { get; set; }
    public bool? AudioContinuityKnown { get; set; }
    public ScreenSegmentAudioEvidence? SystemEvidence { get; set; }
    public ScreenSegmentAudioEvidence? MicrophoneEvidence { get; set; }
    public long? DurationMicroseconds { get; set; }
    public long? CapturedFrames { get; set; }
    public long? EncodedFrames { get; set; }
    public long? DroppedFrames { get; set; }
    public string? MediaSha256 { get; set; }
    public long? MediaSizeBytes { get; set; }
    public string? Message { get; set; }
}

public sealed class ScreenSegmentAudioEvidence
{
    public long? HostOriginMicroseconds { get; set; }
    public long? StartedUnixMs { get; set; }
    public long? FinishedUnixMs { get; set; }
    public string? PauseTimelineId { get; set; }
    public string? FragmentRelativePath { get; set; }
    public string? FragmentSha256 { get; set; }
    public long? FragmentSizeBytes { get; set; }
    public string? SourceRelativePath { get; set; }
    public string? SourceSha256 { get; set; }
    public long? SourceSizeBytes { get; set; }
    public long OutputFrames { get; set; }
    public bool UpstreamContinuityKnown { get; set; }
    public bool Saved { get; set; }
    public long GapFrames { get; set; }
    public long DroppedFrames { get; set; }
}

public sealed class SegmentedScreenManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string SessionId { get; set; } = "";
    public int Revision { get; set; }
    public long CreatedUnixMs { get; set; }
    public string State { get; set; } = "recording";
    public List<ScreenSegmentRecord> Segments { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(SegmentedScreenManifest))]
public partial class SegmentedScreenManifestJsonContext : JsonSerializerContext;
