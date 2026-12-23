using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using OpenCap.Core.Meetings;

namespace OpenCap.Core.Recording;

/// <summary>Anonymous session-local slots; they are neither people nor audio input channels.</summary>
public sealed record OnlineSpeakerInterval(ulong StartMs, ulong EndMs, uint Slot, bool Stable = false)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

/// <summary>Provisional streaming state. A later revision replaces the entire backend view.</summary>
public sealed record OnlineSpeakerSnapshot(long Revision, long InputEndSample, bool Finished,
    IReadOnlyList<OnlineSpeakerInterval> Intervals, long ElapsedMilliseconds, long LastPushMilliseconds, long PendingFrames);

public sealed record OnlineSpeakerRevisionEvidence(long Revision, long InputEndSample, long ElapsedMilliseconds,
    long LastPushMilliseconds, long PendingFrames, int IntervalCount, string IntervalsSha256, bool BackendFinished);

/// <summary>Evidence saved with a live transcript; all automatic identities remain tentative.</summary>
public sealed class RecordedOnlineSpeakers
{
    public int SchemaVersion { get; set; } = 1;
    public string Backend { get; set; } = "nemo-speech-cpp";
    public string AbiRevision { get; set; } = "e790e463b2913cff9f989a3df224c587f14b4c5c";
    /// <summary>The ABI contract is pinned; the user-selected binary's source revision is not independently verified.</summary>
    public bool LibraryRevisionVerified { get; set; }
    public string ModelSha256 { get; set; } = "";
    public string LibrarySha256 { get; set; } = "";
    public string LibraryVersion { get; set; } = "";
    public bool FilesVerifiedAfterUse { get; set; }
    public long Revision { get; set; }
    public long InputEndSample { get; set; }
    public long ExpectedEndSample { get; set; }
    public long DroppedFrames { get; set; }
    public long GapCount { get; set; }
    public bool GapsTruncated { get; set; }
    public AudioGapRange[] Gaps { get; set; } = [];
    public bool Finished { get; set; }
    public bool Cancelled { get; set; }
    public string? IncompleteReason { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public long LastPushMilliseconds { get; set; }
    public long MaximumPushMilliseconds { get; set; }
    public long? FirstSegmentMilliseconds { get; set; }
    public long SnapshotCount { get; set; }
    public bool RevisionHistoryTruncated { get; set; }
    public OnlineSpeakerRevisionEvidence[] RevisionHistory { get; set; } = [];
    public long PendingFrames { get; set; }
    public OnlineSpeakerInterval[] Intervals { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Constructs the same tentative turn representation for live evidence and meeting import.</summary>
public static class OnlineSpeakerEvidence
{
    public const string PinnedModelSha256 = "08456d9e22cd9a323c0364d98375f3746d6e68507ebb705cd46438c534c7a3a1";
    public const string PinnedAbiRevision = "e790e463b2913cff9f989a3df224c587f14b4c5c";

    public static void ValidateJsonShape(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("实时稿格式无效。");
        JsonProperty[] fields = root.EnumerateObject().Where(field => field.Name == "online_speakers").ToArray();
        if (fields.Length == 0) return;
        if (fields.Length != 1) throw new InvalidDataException("在线说话人证据字段重复。");
        JsonElement online = fields[0].Value;
        if (online.ValueKind == JsonValueKind.Null) return;
        if (online.ValueKind != JsonValueKind.Object || DuplicateFields(online))
            throw new InvalidDataException("在线说话人证据格式无效或字段重复。");
        foreach (string name in new[] { "intervals", "gaps", "revision_history" })
            if (online.TryGetProperty(name, out JsonElement array) && array.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && DuplicateFields(item))
                        throw new InvalidDataException("在线说话人区间或缺口字段重复。");
    }

    private static bool DuplicateFields(JsonElement element)
        => element.EnumerateObject().GroupBy(field => field.Name, StringComparer.Ordinal).Any(group => group.Count() > 1);

    public static void Validate(RecordedOnlineSpeakers value, long expectedEndSample)
    {
        if (value is null || value.SchemaVersion != 1 || value.Backend != "nemo-speech-cpp" || value.AbiRevision != PinnedAbiRevision
            || !string.Equals(value.ModelSha256, PinnedModelSha256, StringComparison.OrdinalIgnoreCase)
            || value.LibraryRevisionVerified || (value.FilesVerifiedAfterUse && !IsHash(value.LibrarySha256))
            || (value.FilesVerifiedAfterUse && !ValidVersion(value.LibraryVersion))
            || (!value.FilesVerifiedAfterUse && !string.IsNullOrEmpty(value.LibraryVersion) && !ValidVersion(value.LibraryVersion))
            || (!value.FilesVerifiedAfterUse && !string.IsNullOrEmpty(value.LibrarySha256) && !IsHash(value.LibrarySha256))
            || expectedEndSample < 0 || value.ExpectedEndSample != expectedEndSample
            || value.InputEndSample < 0 || value.InputEndSample > expectedEndSample || value.Revision < 0
            || value.DroppedFrames < 0 || value.GapCount < 0 || value.Gaps is null || value.Gaps.Length > 64
            || value.GapCount < value.Gaps.Length || value.GapsTruncated != (value.GapCount > value.Gaps.Length)
            || value.Intervals is null || value.Intervals.Length > 100_000 || (value.Intervals.Length > 0 && value.Revision == 0)
            || value.ElapsedMilliseconds < 0 || value.LastPushMilliseconds < 0 || value.MaximumPushMilliseconds < 0
            || value.SnapshotCount != value.Revision || value.PendingFrames != expectedEndSample - value.InputEndSample
            || value.FirstSegmentMilliseconds is < 0
            || value.RevisionHistory is null || value.RevisionHistory.Length > 512
            || value.SnapshotCount < value.RevisionHistory.Length
            || value.RevisionHistoryTruncated != (value.SnapshotCount > value.RevisionHistory.Length)
            || (value.FilesVerifiedAfterUse && value.Revision > 0 && value.RevisionHistory.Length == 0)
            || value.IncompleteReason is { Length: > 4096 }
            || (value.Finished && (value.Revision == 0 || !value.FilesVerifiedAfterUse || value.Cancelled || value.IncompleteReason is not null
                || value.InputEndSample != expectedEndSample || value.GapCount != 0)))
            throw new InvalidDataException("在线说话人证据无效，未应用到会议。");
        long previousRevision = 0, previousInput = 0;
        foreach (OnlineSpeakerRevisionEvidence revision in value.RevisionHistory)
        {
            if (revision is null || revision.Revision <= previousRevision || revision.Revision > value.Revision
                || revision.InputEndSample < previousInput || revision.InputEndSample > value.InputEndSample
                || revision.ElapsedMilliseconds < 0 || revision.LastPushMilliseconds < 0 || revision.PendingFrames < 0
                || revision.IntervalCount is < 0 or > 100_000 || !IsHash(revision.IntervalsSha256))
                throw new InvalidDataException("在线说话人修订历史无效。");
            previousRevision = revision.Revision; previousInput = revision.InputEndSample;
        }
        long previous = 0;
        foreach (AudioGapRange gap in value.Gaps)
        {
            if (gap.StartSample < previous || gap.EndSample <= gap.StartSample || gap.EndSample > expectedEndSample)
                throw new InvalidDataException("在线说话人缺口范围无效。");
            previous = gap.EndSample;
        }
        foreach (OnlineSpeakerInterval interval in value.Intervals)
        {
            if (interval is null || interval.Slot is < 1 or > 8 || interval.StartMs >= interval.EndMs
                || interval.EndMs > (ulong)(value.InputEndSample / 48))
                throw new InvalidDataException("在线说话人区间超出已处理的音频。");
            if (value.Gaps.Any(gap => (ulong)(gap.StartSample / 48) < interval.EndMs
                && (ulong)(gap.EndSample / 48 + (gap.EndSample % 48 == 0 ? 0 : 1)) > interval.StartMs))
                throw new InvalidDataException("在线说话人区间与缺口重叠。");
        }
        if (value.RevisionHistory.Length > 0 && (value.RevisionHistory[^1].Revision != value.Revision
            || value.RevisionHistory[^1].IntervalCount != value.Intervals.Length
            || !string.Equals(value.RevisionHistory[^1].IntervalsSha256, IntervalsFingerprint(value.Intervals), StringComparison.OrdinalIgnoreCase)
            || (value.Finished && (!value.RevisionHistory[^1].BackendFinished
                || value.RevisionHistory[^1].InputEndSample != value.InputEndSample))))
            throw new InvalidDataException("在线说话人最终区间与修订指纹不一致。");
    }

    /// <summary>SHA-256 over the fixed-width little-endian interval sequence and its stability flags.</summary>
    public static string IntervalsFingerprint(IReadOnlyList<OnlineSpeakerInterval> intervals)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("opencap-speaker-snapshot-v1\0"u8);
        Span<byte> bytes = stackalloc byte[21];
        foreach (OnlineSpeakerInterval turn in intervals)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, turn.StartMs);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], turn.EndMs);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[16..], turn.Slot);
            bytes[20] = turn.Stable ? (byte)1 : (byte)0;
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);
    private static bool ValidVersion(string? text) => text == "0.3.0" || text is { Length: <= 128 } && text.StartsWith("0.3.0+", StringComparison.Ordinal);

    public static Transcript AsTranscript(IReadOnlyList<OnlineSpeakerInterval> intervals, long offsetMilliseconds = 0)
    {
        if (offsetMilliseconds < 0) throw new InvalidDataException("说话人时间偏移无效。");
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartArray();
            foreach (OnlineSpeakerInterval turn in intervals)
            {
                if (turn is null || turn.StartMs >= turn.EndMs || turn.Slot is < 1 or > 8)
                    throw new InvalidDataException("在线说话人区间无效。");
                writer.WriteStartObject();
                writer.WriteNumber("start_ms", checked(turn.StartMs + (ulong)offsetMilliseconds));
                writer.WriteNumber("end_ms", checked(turn.EndMs + (ulong)offsetMilliseconds));
                writer.WriteNumber("speaker", turn.Slot);
                writer.WriteString("identity_state", "tentative");
                writer.WriteString("timing_state", turn.Stable ? "stable" : "tentative");
                if (turn.Extra is not null)
                    foreach ((string key, JsonElement value) in turn.Extra)
                        if (key is not ("start_ms" or "end_ms" or "speaker" or "slot" or "stable" or "identity_state" or "timing_state"))
                        { writer.WritePropertyName(key); value.WriteTo(writer); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        using JsonDocument document = JsonDocument.Parse(bytes.ToArray());
        return new Transcript { Extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            { ["speaker_turns"] = document.RootElement.Clone() } };
    }
}
