using System.Globalization;
using System.Text.Json;

namespace OpenCap.Core.Meetings;

/// <summary>A speaker ID and its display name; a null ID denotes an unattributed interval.</summary>
public sealed record TranscriptSpeakerReference(uint? Id, string Name);

/// <summary>Reads legacy speaker annotations without rewriting or discarding their original JSON.</summary>
public sealed class TranscriptSpeakerTimeline
{
    private readonly record struct Turn(ulong Start, ulong End, uint Speaker, bool Tentative);
    private readonly Turn[] _turns;
    private readonly ulong[] _prefixEnd;
    private readonly bool _hasAmbiguousTurns;
    private readonly Dictionary<uint, string> _names = [];

    public TranscriptSpeakerTimeline(Transcript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var turns = new List<Turn>();
        JsonElement array = default;
        bool hasTurns = transcript.Extra?.TryGetValue("speaker_turns", out array) == true;
        if (hasTurns && array.ValueKind != JsonValueKind.Array)
            _hasAmbiguousTurns = true;
        else if (hasTurns && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || HasDuplicateFields(item)
                    || !item.TryGetProperty("start_ms", out JsonElement start)
                    || start.ValueKind != JsonValueKind.Number || !start.TryGetUInt64(out ulong startMs)
                    || !item.TryGetProperty("end_ms", out JsonElement end) || end.ValueKind != JsonValueKind.Number
                    || !end.TryGetUInt64(out ulong endMs) || startMs >= endMs
                    || !item.TryGetProperty("speaker", out JsonElement speaker) || speaker.ValueKind != JsonValueKind.Number
                    || !speaker.TryGetUInt32(out uint speakerId))
                {
                    _hasAmbiguousTurns = true;
                    continue;
                }
                bool tentative = item.TryGetProperty("identity_state", out JsonElement state)
                    && (state.ValueKind != JsonValueKind.String || state.GetString() != "confirmed");
                turns.Add(new Turn(startMs, endMs, speakerId, tentative));
            }
        }
        if (transcript.Extra?.TryGetValue("speaker_names", out JsonElement names) == true && names.ValueKind == JsonValueKind.Object)
        {
            var numericNames = new Dictionary<uint, List<JsonElement>>();
            foreach (JsonProperty property in names.EnumerateObject())
            {
                if (!uint.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out uint id)) continue;
                if (!numericNames.TryGetValue(id, out List<JsonElement>? values)) numericNames.Add(id, values = []);
                values.Add(property.Value);
            }
            foreach ((uint id, List<JsonElement> values) in numericNames)
            {
                if (values.Count != 1 || values[0].ValueKind != JsonValueKind.Object || HasDuplicateFields(values[0])
                    || !values[0].TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(name.GetString())) continue;
                string label = name.GetString()!;
                if (values[0].TryGetProperty("matched", out JsonElement matched) && matched.ValueKind == JsonValueKind.True)
                    label += "（声纹匹配待核对）";
                _names[id] = label;
            }
        }
        _turns = turns.OrderBy(turn => turn.Start).ThenBy(turn => turn.End).ThenBy(turn => turn.Speaker).ToArray();
        _prefixEnd = new ulong[_turns.Length];
        ulong maximum = 0;
        for (int i = 0; i < _turns.Length; i++) _prefixEnd[i] = maximum = Math.Max(maximum, _turns[i].End);
    }

    public string Label(ulong startMs, ulong endMs)
    {
        if (_turns.Length == 0) return _hasAmbiguousTurns ? "说话人未确定" : "";
        if (endMs <= startMs) return "说话人未确定";
        int lower = 0, upper = _turns.Length;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (_turns[middle].Start < endMs) lower = middle + 1; else upper = middle;
        }
        int end = lower;
        lower = 0;
        upper = end;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (_prefixEnd[middle] <= startMs) lower = middle + 1; else upper = middle;
        }
        var speakers = new SortedDictionary<uint, bool>();
        var covered = new List<(ulong Start, ulong End)>();
        for (int i = lower; i < end; i++)
        {
            Turn turn = _turns[i];
            ulong left = Math.Max(startMs, turn.Start), right = Math.Min(endMs, turn.End);
            if (left >= right) continue;
            speakers[turn.Speaker] = speakers.GetValueOrDefault(turn.Speaker) || turn.Tentative;
            covered.Add((left, right));
        }
        if (speakers.Count == 0) return "说话人未确定";
        string[] labels = speakers.Select(pair => (_names.GetValueOrDefault(pair.Key) ?? $"说话人 {pair.Key}")
            + (pair.Value ? "（暂定）" : "")).ToArray();
        if (labels.Length > 1) return string.Join(" / ", labels) + "（多人／待核对）";
        covered.Sort(static (left, right) => left.Start != right.Start ? left.Start.CompareTo(right.Start) : left.End.CompareTo(right.End));
        ulong cursor = startMs;
        foreach (var interval in covered)
        {
            if (interval.Start > cursor) return labels[0] + " / 未确定";
            cursor = Math.Max(cursor, interval.End);
            if (cursor >= endMs) return _hasAmbiguousTurns ? labels[0] + " / 未确定" : labels[0];
        }
        return labels[0] + " / 未确定";
    }

    /// <summary>Returns each overlapping speaker and, when needed, an unattributed interval.</summary>
    public IReadOnlyList<TranscriptSpeakerReference> Speakers(ulong startMs, ulong endMs)
    {
        if (_turns.Length == 0 || endMs <= startMs) return [new(null, "未确定")];
        int lower = 0, upper = _turns.Length;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (_turns[middle].Start < endMs) lower = middle + 1; else upper = middle;
        }
        int end = lower;
        lower = 0;
        upper = end;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (_prefixEnd[middle] <= startMs) lower = middle + 1; else upper = middle;
        }
        var ids = new SortedSet<uint>();
        var covered = new List<(ulong Start, ulong End)>();
        for (int i = lower; i < end; i++)
        {
            Turn turn = _turns[i];
            ulong left = Math.Max(startMs, turn.Start), right = Math.Min(endMs, turn.End);
            if (left >= right) continue;
            ids.Add(turn.Speaker);
            covered.Add((left, right));
        }
        var result = ids.Select(id => new TranscriptSpeakerReference(id, _names.GetValueOrDefault(id) ?? $"说话人 {id}")).ToList();
        covered.Sort(static (left, right) => left.Start != right.Start ? left.Start.CompareTo(right.Start) : left.End.CompareTo(right.End));
        ulong cursor = startMs;
        foreach (var interval in covered)
        {
            if (interval.Start > cursor) break;
            cursor = Math.Max(cursor, interval.End);
            if (cursor >= endMs) break;
        }
        if (cursor < endMs || _hasAmbiguousTurns) result.Add(new TranscriptSpeakerReference(null, "未确定"));
        return result;
    }

    private static bool HasDuplicateFields(JsonElement value)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty field in value.EnumerateObject())
            if (!seen.Add(field.Name)) return true;
        return false;
    }
}
