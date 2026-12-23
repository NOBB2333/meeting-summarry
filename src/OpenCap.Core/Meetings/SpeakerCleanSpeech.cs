namespace OpenCap.Core.Meetings;

public readonly record struct SpeakerSpeechRange(ulong StartMs, ulong EndMs);

/// <summary>Finds speech with exactly one active speaker, excluding known gaps.</summary>
public static class SpeakerCleanSpeech
{
    private readonly record struct Event(ulong Time, uint Speaker, int Delta, bool Gap);

    public static IReadOnlyDictionary<uint, IReadOnlyList<SpeakerSpeechRange>> Find(
        IReadOnlyList<SpeakerTurn> turns, IReadOnlyList<SpeakerSpeechRange> gaps, CancellationToken token = default)
    {
        var events = new List<Event>(checked((turns.Count + gaps.Count) * 2));
        foreach (SpeakerTurn turn in turns)
        {
            token.ThrowIfCancellationRequested();
            if (turn.EndMs <= turn.StartMs) continue;
            events.Add(new Event(turn.StartMs, turn.Speaker, 1, false));
            events.Add(new Event(turn.EndMs, turn.Speaker, -1, false));
        }
        foreach (SpeakerSpeechRange gap in gaps)
        {
            token.ThrowIfCancellationRequested();
            if (gap.EndMs <= gap.StartMs) continue;
            events.Add(new Event(gap.StartMs, 0, 1, true));
            events.Add(new Event(gap.EndMs, 0, -1, true));
        }
        events.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        var active = new Dictionary<uint, int>();
        var regions = new Dictionary<uint, List<SpeakerSpeechRange>>();
        int gapDepth = 0, index = 0;
        ulong previous = 0;
        while (index < events.Count)
        {
            token.ThrowIfCancellationRequested();
            ulong at = events[index].Time;
            if (at > previous && gapDepth == 0 && active.Count == 1)
            {
                uint id = active.Keys.First();
                if (!regions.TryGetValue(id, out List<SpeakerSpeechRange>? ranges)) regions.Add(id, ranges = []);
                if (ranges.Count > 0 && ranges[^1].EndMs == previous) ranges[^1] = new SpeakerSpeechRange(ranges[^1].StartMs, at);
                else ranges.Add(new SpeakerSpeechRange(previous, at));
            }
            while (index < events.Count && events[index].Time == at)
            {
                Event item = events[index++];
                if (item.Gap) gapDepth += item.Delta;
                else
                {
                    int count = active.GetValueOrDefault(item.Speaker) + item.Delta;
                    if (count == 0) active.Remove(item.Speaker); else active[item.Speaker] = count;
                }
            }
            previous = at;
        }
        return regions.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<SpeakerSpeechRange>)pair.Value.ToArray());
    }
}
