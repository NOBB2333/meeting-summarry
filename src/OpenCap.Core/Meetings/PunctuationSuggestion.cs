using System.Text;

namespace OpenCap.Core.Meetings;

public sealed record PunctuationSuggestion(TranscriptSegmentVersion Original, string Text);

/// <summary>Only permits insertion of supported punctuation; every original character stays unchanged and in order.</summary>
public static class PunctuationInvariant
{
    public static bool PreservesContent(string original, string candidate)
    {
        if (original is null || candidate is null) return false;
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            _ = utf8.GetByteCount(original);
            _ = utf8.GetByteCount(candidate);
        }
        catch (EncoderFallbackException) { return false; }
        Rune[] before = original.EnumerateRunes().ToArray();
        int index = 0;
        foreach (Rune value in candidate.EnumerateRunes())
        {
            if (index < before.Length && value == before[index]) index++;
            else if (!IsPunctuation(value)) return false;
        }
        return index == before.Length;
    }

    public static bool IsPunctuation(Rune value) => value.Value is
        '，' or '。' or '？' or '！' or '；' or '：' or '、' or ',' or '.' or '?' or '!' or ';' or ':';
}
