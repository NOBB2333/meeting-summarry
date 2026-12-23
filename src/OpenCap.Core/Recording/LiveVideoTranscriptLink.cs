using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

/// <summary>Connects an unchanged audio-relative live transcript to a verified combined video.</summary>
public sealed class LiveVideoTranscriptLink
{
    public int SchemaVersion { get; set; } = 1;
    public string Kind { get; set; } = "opencap_live_video_link";
    public string VideoFileName { get; set; } = "";
    public string VideoSha256 { get; set; } = "";
    public long VideoSizeBytes { get; set; }
    public string TranscriptRelativePath { get; set; } = "";
    public string TranscriptSha256 { get; set; } = "";
    public long TranscriptSizeBytes { get; set; }
    public long AudioOffsetMilliseconds { get; set; }
    public int VideoAudioStreamIndex { get; set; } = 1;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(LiveVideoTranscriptLink))]
public partial class LiveVideoTranscriptLinkJsonContext : JsonSerializerContext;
