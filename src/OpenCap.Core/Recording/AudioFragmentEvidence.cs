using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

/// <summary>Evidence for a failed audio capture; ranges refer to the original fragment timeline.</summary>
public sealed class AudioFragmentEvidence
{
    public int SchemaVersion { get; set; } = 1;
    public bool CaptureIncomplete { get; set; } = true;
    public string MediaSha256 { get; set; } = "";
    public long MediaSizeBytes { get; set; }
    public string TimelineMediaSha256 { get; set; } = "";
    public string Source { get; set; } = "input";
    public int SampleRate { get; set; } = 48_000;
    public long TimelineFrames { get; set; }
    /// <summary>The original fragment writer accepted the ranges and finalized that fragment.</summary>
    public bool TimelineRangesCommitted { get; set; }
    /// <summary>The writer accepted these ranges and finalized this media; this is not a decode test.</summary>
    public bool RangesCommittedToMedia { get; set; }
    public bool UpstreamContinuityKnown { get; set; }
    public bool SamplesTruncated { get; set; }
    public AudioGapRange[] Samples { get; set; } = [];
    public bool GapsTruncated { get; set; }
    public AudioGapRange[] Gaps { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(AudioFragmentEvidence))]
public partial class AudioFragmentEvidenceJsonContext : JsonSerializerContext;
