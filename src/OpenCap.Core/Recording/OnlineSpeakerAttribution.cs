using System.Text.Json;
using OpenCap.Core.Meetings;

namespace OpenCap.Core.Recording;

/// <summary>Describes anonymous attribution without hiding uncovered audio or concurrent speakers.</summary>
public sealed class OnlineSpeakerAttribution
{
    private readonly record struct Range(ulong Start, ulong End, uint Speaker);
    private readonly TranscriptSpeakerTimeline _timeline;
    private readonly Range[] _turns;
    private readonly ulong[] _prefixEnd;

    public OnlineSpeakerAttribution(Transcript transcript)
    {
        _timeline = new TranscriptSpeakerTimeline(transcript);
        var turns = new List<Range>();
        if (transcript.Extra?.TryGetValue("speaker_turns", out JsonElement array) == true && array.ValueKind == JsonValueKind.Array)
            foreach (JsonElement turn in array.EnumerateArray())
                if (turn.ValueKind == JsonValueKind.Object
                    && !turn.EnumerateObject().GroupBy(field => field.Name, StringComparer.Ordinal).Any(group => group.Count() > 1)
                    && turn.TryGetProperty("start_ms", out JsonElement start)
                    && start.ValueKind == JsonValueKind.Number && start.TryGetUInt64(out ulong left)
                    && turn.TryGetProperty("end_ms", out JsonElement end) && end.ValueKind == JsonValueKind.Number
                    && end.TryGetUInt64(out ulong right) && right > left
                    && turn.TryGetProperty("speaker", out JsonElement speaker) && speaker.ValueKind == JsonValueKind.Number
                    && speaker.TryGetUInt32(out uint id)) turns.Add(new Range(left, right, id));
        _turns = turns.OrderBy(turn => turn.Start).ThenBy(turn => turn.End).ThenBy(turn => turn.Speaker).ToArray();
        _prefixEnd = new ulong[_turns.Length];
        ulong maximum = 0;
        for (int i = 0; i < _turns.Length; i++) _prefixEnd[i] = maximum = Math.Max(maximum, _turns[i].End);
    }

    public string Label(ulong start, ulong end)
    {
        string label = _timeline.Label(start, end);
        if (string.IsNullOrEmpty(label)) label = "说话人未确定";
        if (!label.Contains("未确定", StringComparison.Ordinal) && _timeline.Speakers(start, end).Any(item => item.Id is null))
            label += " / 未确定";
        if (end <= start) return label;
        int lower = 0, upper = _turns.Length;
        while (lower < upper) { int mid = lower + (upper - lower) / 2; if (_turns[mid].Start < end) lower = mid + 1; else upper = mid; }
        int limit = lower; lower = 0; upper = limit;
        while (lower < upper) { int mid = lower + (upper - lower) / 2; if (_prefixEnd[mid] <= start) lower = mid + 1; else upper = mid; }
        var active = new Dictionary<uint, int>();
        var endings = new PriorityQueue<uint, ulong>();
        for (int i = lower; i < limit; i++)
        {
            Range turn = _turns[i];
            ulong left = Math.Max(start, turn.Start), right = Math.Min(end, turn.End);
            if (left >= right) continue;
            while (endings.TryPeek(out uint id, out ulong expiry) && expiry <= left)
            {
                endings.Dequeue();
                int count = active[id] - 1;
                if (count == 0) active.Remove(id); else active[id] = count;
            }
            if (active.Count > 1 || (active.Count == 1 && !active.ContainsKey(turn.Speaker))) return label + "（重叠发言）";
            active[turn.Speaker] = active.GetValueOrDefault(turn.Speaker) + 1;
            endings.Enqueue(turn.Speaker, right);
        }
        return label;
    }
}
