using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Meetings;

// The files, not a database, remain authoritative. Fields not understood by
// this version are retained so a later safe writer can round-trip them.
public sealed class MeetingManifest
{
    public uint SchemaVersion { get; set; }
    public string MeetingId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ManagedDirectory { get; set; } = "";
    public List<MeetingAsset> Assets { get; set; } = [];
    public List<string> TranscriptionRuns { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingMetadata
{
    public string? Title { get; set; }
    public List<string> Tags { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingAsset
{
    public string AssetId { get; set; } = "";
    public string Role { get; set; } = "";
    public string Ownership { get; set; } = "";
    public string Path { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class Transcript
{
    public JsonElement? Run { get; set; }
    public JsonElement? Correction { get; set; }
    public ulong? SourceDurationMs { get; set; }
    public string? Source { get; set; }
    public string Model { get; set; } = "";
    public bool Complete { get; set; }
    public bool Cancelled { get; set; }
    public List<ulong[]> Gaps { get; set; } = [];
    public List<TranscriptSegment> Segments { get; set; } = [];
    [JsonIgnore]
    public bool IsComplete => Complete && !Cancelled && Gaps.Count == 0
        && !(Run is { ValueKind: JsonValueKind.Object } run
             && run.TryGetProperty("state", out JsonElement state)
             && state.ValueKind == JsonValueKind.String && state.GetString() == "running")
        && Segments.All(segment => segment.IsConfirmed && segment.EndMs >= segment.StartMs);
    // Other speaker and future fields remain in Extra, including nested content.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class TranscriptSegment
{
    public ulong Id { get; set; }
    public ulong Revision { get; set; }
    public ulong StartMs { get; set; }
    public ulong EndMs { get; set; }
    public string Text { get; set; } = "";
    public bool Finalized { get; set; }
    public bool Correcting { get; set; }
    public SentenceReview? Review { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public bool IsConfirmed => Finalized && !Correcting
        && (Review is null || Review.State is "reviewed" or "restored" or "deferred" or "failed")
        && !(Extra?.TryGetValue("terminal_unconfirmed", out JsonElement value) == true
             && value.ValueKind == JsonValueKind.True);
}

public sealed class SentenceReview
{
    public string State { get; set; } = "";
    public string OriginalText { get; set; } = "";
    public string Model { get; set; } = "";
    public string? RevisedText { get; set; }
    public string? ModelSha256 { get; set; }
    public string? TokensSha256 { get; set; }
    public string? Reason { get; set; }
    public string? PcmFileName { get; set; }
    public string? PcmFileSha256 { get; set; }
    public long? PcmOffsetBytes { get; set; }
    public int? PcmSamples { get; set; }
    public string? PcmSha256 { get; set; }
    public long? QueueMilliseconds { get; set; }
    public long? ProcessingMilliseconds { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MeetingManifest))]
[JsonSerializable(typeof(MeetingMetadata))]
[JsonSerializable(typeof(Transcript))]
[JsonSerializable(typeof(SentenceReview))]
[JsonSerializable(typeof(RecordedTranscriptionRun))]
[JsonSerializable(typeof(LiveRecognitionConfiguration))]
[JsonSerializable(typeof(OnlineFileRecognitionConfiguration))]
[JsonSerializable(typeof(RecordedSeparateAudio))]
public partial class MeetingJsonContext : JsonSerializerContext;
