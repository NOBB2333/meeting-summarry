using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Meetings;

public sealed class MeetingMinutesHistory
{
    public List<MeetingMinutesVersion> Versions { get; set; } = [];
    public List<MeetingMinutesTurn> Conversation { get; set; } = [];
    public ulong? ExportedVersion { get; set; }
    public string? ExportWarning { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingMinutesVersion
{
    public ulong Number { get; set; }
    public ulong CreatedUnix { get; set; }
    public string Instruction { get; set; } = "";
    public string Markdown { get; set; } = "";
    public double? ElapsedSeconds { get; set; }
    [JsonPropertyName("_opencap4_source_evidence")] public List<MinutesSourceEvidence>? SourceEvidence { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingMinutesTurn
{
    public string Request { get; set; } = "";
    public string Reply { get; set; } = "";
    [JsonPropertyName("_opencap4_source_evidence")] public List<MinutesSourceEvidence>? SourceEvidence { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

// Captured when a result was committed; a historical segment is only linked
// again if its identifier, revision, timing and text still match this proof.
public sealed record MinutesSourceEvidence(ulong SegmentId, ulong Revision, ulong StartMs, ulong EndMs, string TextSha256);

public sealed class MeetingLiveNotes
{
    public uint SchemaVersion { get; set; }
    public string MeetingId { get; set; } = "";
    public string RunId { get; set; } = "";
    public ulong Revision { get; set; }
    public ulong RequestGeneration { get; set; }
    // OpenCap 3.x records the revision last covered for every segment.
    public Dictionary<ulong, ulong> Coverage { get; set; } = [];
    public List<MeetingLiveNoteItem> Items { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingLiveNoteItem
{
    public string ItemId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Owner { get; set; }
    public string? Due { get; set; }
    public List<MeetingNoteEvidence> Evidence { get; set; } = [];
    public bool UserLocked { get; set; }
    public bool NeedsReview { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class MeetingNoteEvidence
{
    public ulong SegmentId { get; set; }
    public ulong TextRevision { get; set; }
    public string SpeakerRevision { get; set; } = "";
    public ulong StartMs { get; set; }
    public ulong EndMs { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

// Private recovery document used until a transcription has a real meeting and run identity.
public sealed class LiveMinutesStage
{
    public uint SchemaVersion { get; set; } = 1;
    public string StageId { get; set; } = "";
    public MeetingLiveNotes Notes { get; set; } = new();
    public List<LiveMinutesStageSource> Sources { get; set; } = [];
    public bool InputFinished { get; set; }
    public bool InputComplete { get; set; }
    public bool InputCancelled { get; set; }
    public List<ulong[]> InputGaps { get; set; } = [];
    public string InputKind { get; set; } = "";
    public MediaFingerprint? InputFingerprint { get; set; }
    public int? InputStreamIndex { get; set; }
    public bool InputSourceError { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class LiveMinutesStageSource
{
    public ulong Id { get; set; }
    public ulong Revision { get; set; }
    public ulong StartMs { get; set; }
    public ulong EndMs { get; set; }
    public string Text { get; set; } = "";
    public string SpeakerRevision { get; set; } = "";
    public string SpeakerLabel { get; set; } = "";
    public bool Stable { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed record MeetingSupplement(MeetingMinutesHistory? History, string? LegacySummary, string? Notes,
    MeetingLiveNotes? LiveNotes, IReadOnlyList<string> Issues);

public interface IMeetingSupplementReader
{
    Task<MeetingSupplement> ReadAsync(MeetingSnapshot meeting, CancellationToken cancellationToken = default);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MeetingMinutesHistory))]
[JsonSerializable(typeof(MeetingMinutesVersion))]
[JsonSerializable(typeof(MeetingMinutesTurn))]
[JsonSerializable(typeof(MeetingLiveNotes))]
[JsonSerializable(typeof(MeetingLiveNoteItem))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(LiveMinutesStage))]
public partial class MeetingSupplementJsonContext : JsonSerializerContext;
