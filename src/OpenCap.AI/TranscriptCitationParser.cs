using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpenCap.Core.Meetings;

namespace OpenCap.AI;

public sealed record TranscriptCitation(ulong SegmentId, ulong Revision, ulong StartMs, ulong EndMs, string Text)
{
    public string Label => $"段 {SegmentId} · {StartMs / 60_000:D2}:{StartMs / 1000 % 60:D2} · "
        + (Text.Length <= 80 ? Text : Text[..(char.IsHighSurrogate(Text[79]) ? 79 : 80)] + "…");
}

public sealed record TranscriptCitations(IReadOnlyList<TranscriptCitation> Resolved, int Unresolved, bool Truncated);

/// <summary>Only exposes cited identifiers that uniquely match a confirmed source segment.</summary>
public static class TranscriptCitationParser
{
    public static List<MinutesSourceEvidence> Evidence(TranscriptCitations citations)
        => citations.Resolved.Select(source => new MinutesSourceEvidence(source.SegmentId, source.Revision, source.StartMs,
            source.EndMs, Hash(source.Text))).ToList();

    /// <summary>Legacy or changed sources have no verified historical link and are never silently guessed.</summary>
    public static TranscriptCitations ParseHistorical(string answer, Transcript transcript, IReadOnlyList<MinutesSourceEvidence>? evidence)
    {
        TranscriptCitations current = Parse(answer, transcript);
        var proof = (evidence ?? []).Where(item => item is not null).GroupBy(item => item.SegmentId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var resolved = new List<TranscriptCitation>();
        int unresolved = current.Unresolved;
        foreach (TranscriptCitation source in current.Resolved)
        {
            if (!proof.TryGetValue(source.SegmentId, out MinutesSourceEvidence[]? matches) || matches.Length != 1
                || matches[0].Revision != source.Revision || matches[0].StartMs != source.StartMs
                || matches[0].EndMs != source.EndMs || matches[0].TextSha256 != Hash(source.Text)) unresolved++;
            else resolved.Add(source);
        }
        return new TranscriptCitations(resolved, unresolved, current.Truncated);
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static TranscriptCitations Parse(string answer, Transcript transcript)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(transcript);
        var candidates = transcript.Segments.GroupBy(segment => segment.Id).ToDictionary(group => group.Key, group => group.ToArray());
        var seen = new HashSet<ulong>();
        var resolved = new List<TranscriptCitation>();
        int unresolved = 0, cursor = 0;
        bool truncated = false;
        while ((cursor = answer.IndexOf("[段", cursor, StringComparison.Ordinal)) >= 0)
        {
            int start = cursor + 2, end = start;
            while (end < answer.Length && answer[end] is >= '0' and <= '9') end++;
            cursor = end > cursor ? end : cursor + 2;
            if (end == start || end >= answer.Length || (answer[end] != ']' && !char.IsWhiteSpace(answer[end]))) continue;
            int closing = answer.IndexOf(']', end);
            if (closing < 0 || closing - end > 256) continue;
            if (!ulong.TryParse(answer.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                || !seen.Add(id)) continue;
            if (seen.Count > 200) { truncated = true; break; }
            if (!candidates.TryGetValue(id, out TranscriptSegment[]? segments) || segments.Length != 1
                || !segments[0].IsConfirmed || segments[0].EndMs < segments[0].StartMs || string.IsNullOrWhiteSpace(segments[0].Text))
            {
                unresolved++;
                continue;
            }
            TranscriptSegment segment = segments[0];
            resolved.Add(new TranscriptCitation(segment.Id, segment.Revision, segment.StartMs, segment.EndMs, segment.Text));
        }
        return new TranscriptCitations(resolved, unresolved, truncated);
    }
}
