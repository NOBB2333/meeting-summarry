namespace OpenCap.Core.Meetings;

/// <summary>Finds the latest active sentence without assuming that historical segments never overlap.</summary>
public sealed class PlaybackTimeline
{
    private readonly (PlaybackSegment Segment, int Index)[] _ordered;
    private readonly ulong[] _maximumEnd;
    private readonly int _leafCount;

    public PlaybackTimeline(IReadOnlyList<PlaybackSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        _ordered = segments.Select((segment, index) => (Segment: segment, Index: index))
            .Where(item => item.Segment.EndMs > item.Segment.StartMs)
            .OrderBy(item => item.Segment.StartMs).ThenBy(item => item.Index).ToArray();
        // A prefix maximum permits linear scans when an early segment overlaps a long meeting.
        // The tree skips whole expired ranges and keeps each playback update logarithmic.
        _leafCount = 1;
        while (_leafCount < _ordered.Length) _leafCount = checked(_leafCount * 2);
        _maximumEnd = new ulong[checked(_leafCount * 2)];
        for (int i = 0; i < _ordered.Length; i++) _maximumEnd[_leafCount + i] = _ordered[i].Segment.EndMs;
        for (int i = _leafCount - 1; i > 0; i--) _maximumEnd[i] = Math.Max(_maximumEnd[i * 2], _maximumEnd[i * 2 + 1]);
    }

    public int FindActiveIndex(ulong positionMs)
    {
        int lower = 0, upper = _ordered.Length;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (_ordered[middle].Segment.StartMs <= positionMs) lower = middle + 1; else upper = middle;
        }
        int index = FindRightmost(1, 0, _leafCount, lower, positionMs);
        return index < 0 ? -1 : _ordered[index].Index;
    }

    private int FindRightmost(int node, int left, int right, int limit, ulong position)
    {
        if (left >= limit || _maximumEnd[node] <= position) return -1;
        if (right - left == 1) return left;
        int middle = left + (right - left) / 2;
        int later = FindRightmost(node * 2 + 1, middle, right, limit, position);
        return later >= 0 ? later : FindRightmost(node * 2, left, middle, limit, position);
    }
}
