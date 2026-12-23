using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCap.Core.Meetings;

/// <summary>Character offsets use UTF-16, converted from the persisted UTF-8 byte offsets.</summary>
public sealed record PlaybackTimedWord(int Start, int Length, ulong StartMs, ulong EndMs);
public sealed record PlaybackTokenStart(int Start, int Length, ulong StartMs);

public enum TranscriptTimingStatus { None, Invalid, Unmapped, Words, TokenStarts }

/// <summary>Parsed historic timing is evidence, not an accuracy guarantee or a media verification.</summary>
public sealed record TranscriptTimingEvidence(TranscriptTimingStatus Status, string Description,
    IReadOnlyList<PlaybackTimedWord> Words, IReadOnlyList<PlaybackTokenStart> Tokens)
{
    public static TranscriptTimingEvidence None { get; } = new(TranscriptTimingStatus.None, "无词或 token 时间，按句段播放。", [], []);
    public static TranscriptTimingEvidence Invalid { get; } = new(TranscriptTimingStatus.Invalid, "词或 token 时间证据不完整、已失效或与来源不一致，按句段播放。", [], []);

    /// <summary>Find a word only during its reported interval; silence and gaps remain unhighlighted.</summary>
    public int FindWord(ulong positionMs)
    {
        int low = 0, high = Words.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (Words[middle].StartMs <= positionMs) low = middle + 1; else high = middle;
        }
        int index = low - 1;
        return index >= 0 && positionMs < Words[index].EndMs ? index : -1;
    }
}

/// <summary>
/// Reads OpenCap 3's word_alignment_v1 and raw_token_timing without mutating them.
/// A caller must still verify the actual playback file and the player's audio track.
/// </summary>
public sealed class TranscriptWordTimingIndex
{
    private const string NemotronModel = "Nemotron 3.5 ASR Streaming 0.6B";
    private const string NemotronSha256 = "a5c435f294eea8f88ce68dd27b8c3bfea7f777cb2fbba04fcd30eaa555f429ae";
    private static readonly ulong MaximumTimeMs = (ulong)(TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond);
    private readonly Dictionary<TranscriptSegment, TranscriptTimingEvidence> _evidence = new();
    private readonly HashSet<TranscriptSegment> _validSecondPass = [];

    public TranscriptWordTimingIndex(Transcript transcript, MeetingManifest? manifest)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (transcript.Segments is null || transcript.Gaps is null) return;
        TranscriptSegment[] segments = transcript.Segments.Where(segment => segment is not null).ToArray();
        Dictionary<ulong, int> ids = segments.GroupBy(segment => segment.Id).ToDictionary(group => group.Key, group => group.Count());
        // A word belonging to overlapping sentences or an audio gap cannot be attributed safely.
        var overlaps = new HashSet<TranscriptSegment>();
        TranscriptSegment[] ordered = segments.Where(segment => segment.EndMs > segment.StartMs)
            .OrderBy(segment => segment.StartMs).ThenBy(segment => segment.EndMs).ToArray();
        bool invalidGaps = transcript.Gaps.Any(gap => gap is null || gap.Length != 2 || gap[1] <= gap[0]);
        (ulong Start, ulong End)[] gaps = invalidGaps ? [] : transcript.Gaps.Select(gap => (Start: gap[0], End: gap[1]))
            .OrderBy(gap => gap.Start).ToArray();
        var gapPrefixEnd = new ulong[gaps.Length];
        ulong gapMaximum = 0;
        for (int i = 0; i < gaps.Length; i++) gapPrefixEnd[i] = gapMaximum = Math.Max(gapMaximum, gaps[i].End);
        bool GapOverlaps(ulong start, ulong end)
        {
            if (invalidGaps) return true;
            int low = 0, high = gaps.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (gaps[middle].Start < end) low = middle + 1; else high = middle;
            }
            return low > 0 && gapPrefixEnd[low - 1] > start;
        }
        bool sourceValid = TrySource(transcript.Run, manifest, out SourceEvidence source);
        ulong maximumEnd = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            TranscriptSegment current = ordered[i];
            if (i > 0 && current.StartMs < maximumEnd) overlaps.Add(current);
            if (i + 1 < ordered.Length && ordered[i + 1].StartMs < current.EndMs) overlaps.Add(current);
            maximumEnd = Math.Max(maximumEnd, current.EndMs);
        }
        foreach (TranscriptSegment segment in segments)
        {
            bool present = segment.Extra?.ContainsKey("word_alignment_v1") == true
                || segment.Extra?.ContainsKey("raw_token_timing") == true
                || segment.Extra?.ContainsKey("second_pass_token_timing_v1") == true;
            if (!present)
            {
                _evidence[segment] = Observation(segment) ?? TranscriptTimingEvidence.None;
                continue;
            }
            if (!segment.IsConfirmed || ids[segment.Id] != 1 || overlaps.Contains(segment)
                || segment.EndMs <= segment.StartMs || segment.EndMs > MaximumTimeMs
                || (transcript.SourceDurationMs is ulong duration && segment.EndMs > duration)
                || GapOverlaps(segment.StartMs, segment.EndMs)
                || !sourceValid
                || !TryBoundaries(segment.Text, out int[] boundaries, out byte[] textBytes))
            {
                _evidence[segment] = Observation(segment) ?? TranscriptTimingEvidence.Invalid;
                continue;
            }
            string hash = Convert.ToHexStringLower(SHA256.HashData(textBytes));
            bool validSecondPass = segment.Extra!.TryGetValue("second_pass_token_timing_v1", out JsonElement secondPass)
                && TryTokens(segment, source, secondPass, boundaries, hash, true, out _);
            if (validSecondPass) _validSecondPass.Add(segment);
            if (segment.Extra!.TryGetValue("word_alignment_v1", out JsonElement alignment)
                && TryWords(segment, source, alignment, boundaries, hash, out TranscriptTimingEvidence? words))
                _evidence[segment] = WithUnmappedWordObservation(segment, words!);
            else if (segment.Extra.TryGetValue("raw_token_timing", out JsonElement raw)
                && TryTokens(segment, source, raw, boundaries, hash, false, out TranscriptTimingEvidence? tokens))
                _evidence[segment] = WithUnmappedWordObservation(segment, tokens!);
            else if (validSecondPass && TryTokens(segment, source, secondPass, boundaries, hash, true, out TranscriptTimingEvidence? secondTokens))
                _evidence[segment] = WithUnmappedWordObservation(segment, secondTokens!);
            else _evidence[segment] = Observation(segment) ?? TranscriptTimingEvidence.Invalid;
        }
    }

    public TranscriptTimingEvidence For(TranscriptSegment segment)
        => _evidence.TryGetValue(segment, out TranscriptTimingEvidence? value) ? value : TranscriptTimingEvidence.None;

    public bool IsSecondPassMappingValid(TranscriptSegment segment) => _validSecondPass.Contains(segment);

    /// <summary>Checks recorded source fields and known model hashes; callers still verify the actual media.</summary>
    public static bool HasKnownSource(Transcript transcript, MeetingManifest? manifest)
        => TrySource(transcript.Run, manifest, out _);

    private readonly record struct SourceEvidence(string RunId, string AssetId, string MediaHash, ulong MediaSize,
        ulong StreamIndex, string ModelId, string ModelHash);

    private static bool TrySource(JsonElement? runValue, MeetingManifest? manifest, out SourceEvidence source)
    {
        source = default;
        if (runValue is not { ValueKind: JsonValueKind.Object } run || manifest is null
            || !String(run, "run_id", out string runId) || string.IsNullOrWhiteSpace(runId)
            || !String(run, "meeting_id", out string meetingId) || string.IsNullOrWhiteSpace(meetingId)
            || meetingId != manifest.MeetingId
            || !String(run, "input_asset_id", out string assetId) || string.IsNullOrWhiteSpace(assetId)
            || manifest.Assets is null || manifest.Assets.Count(asset => asset is not null && asset.AssetId == assetId) != 1
            || !manifest.Assets.Any(asset => asset is not null && asset.AssetId == assetId
                && (asset.Role == "source_media" || asset.Ownership == "managed" && (asset.Role is "recording_audio" or "recording_video")))
            || !String(run, "input_integrity", out string integrity) || integrity != "hash_matched_before_and_after"
            || !String(run, "input_kind", out string kind) || kind != "file"
            || !String(run, "model_id", out string modelId) || string.IsNullOrWhiteSpace(modelId)
            || !String(run, "model_sha256", out string modelHash) || !IsKnownRecognitionModel(modelId, modelHash)
            || !Object(run, "input_media_fingerprint", out JsonElement fingerprint)
            || !Fingerprint(fingerprint, out string mediaHash, out ulong size)
            || !Object(run, "input_audio", out JsonElement audio)
            || !UInt(audio, "audio_stream_index", out ulong stream)
            || !Property(audio, "container_origin_known", out JsonElement origin) || origin.ValueKind != JsonValueKind.True
            || !String(audio, "time_mapping", out string mapping)
            || !(mapping == "container_start_resampled_discontinuities_v2"
                || mapping == "opencap4_resampled_discontinuities_v1"
                    && UInt(audio, "discontinuities", out ulong discontinuities) && discontinuities == 0)
            || !OptionalFalse(run, "input_gaps_truncated")) return false;
        source = new(runId, assetId, mediaHash, size, stream, modelId, modelHash);
        return true;
    }

    private static bool TryWords(TranscriptSegment segment, SourceEvidence source, JsonElement value,
        int[] boundaries, string hash, out TranscriptTimingEvidence? result)
    {
        result = null;
        if (value.ValueKind != JsonValueKind.Object
            || !String(value, "source_run_id", out string runId) || runId != source.RunId
            || !String(value, "source_asset_id", out string asset) || asset != source.AssetId
            || !UInt(value, "source_audio_stream_index", out ulong stream) || stream != source.StreamIndex
            || !Object(value, "source_media_fingerprint", out JsonElement fingerprint)
            || !Fingerprint(fingerprint, out string mediaHash, out ulong size)
            || !mediaHash.Equals(source.MediaHash, StringComparison.OrdinalIgnoreCase) || size != source.MediaSize
            || !UInt(value, "segment_id", out ulong segmentId) || segmentId != segment.Id
            || !UInt(value, "segment_start_ms", out ulong segmentStart) || segmentStart != segment.StartMs
            || !UInt(value, "segment_end_ms", out ulong segmentEnd) || segmentEnd != segment.EndMs
            || !UInt(value, "text_revision", out ulong revision) || revision != segment.Revision
            || !String(value, "text_sha256", out string textHash) || !textHash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            || !String(value, "alignment_run_id", out string alignmentRun) || string.IsNullOrWhiteSpace(alignmentRun)
            || !String(value, "model_id", out string modelId) || string.IsNullOrWhiteSpace(modelId)
            || !String(value, "model_sha256", out string modelHash)
            || modelId != NemotronModel || !modelHash.Equals(NemotronSha256, StringComparison.OrdinalIgnoreCase)
            || !String(value, "runtime_sha256", out string runtimeHash) || !IsHash(runtimeHash)
            || !String(value, "method", out string method) || method != "asr_word_timing"
            || !String(value, "timing_detail", out string timingDetail)
            || timingDetail != "decoder_emission_frame_80ms_not_forced_alignment"
            || !Property(value, "words", out JsonElement words) || words.ValueKind != JsonValueKind.Array
            || words.GetArrayLength() is 0 or > 10000) return false;
        var mapped = new List<PlaybackTimedWord>(words.GetArrayLength());
        int previousEnd = 0;
        ulong previousStartMs = segment.StartMs, previousEndMs = segment.StartMs;
        foreach (JsonElement word in words.EnumerateArray())
        {
            if (word.ValueKind != JsonValueKind.Object
                || !UInt(word, "start_byte", out ulong start) || start >= (ulong)boundaries.Length
                || !UInt(word, "end_byte", out ulong end) || end >= (ulong)boundaries.Length || end <= start
                || boundaries[(int)start] < 0 || boundaries[(int)end] < 0
                || boundaries[(int)start] < previousEnd || !OnlySeparators(segment.Text.AsSpan(previousEnd, boundaries[(int)start] - previousEnd))
                || !UInt(word, "start_ms", out ulong startMs) || !UInt(word, "end_ms", out ulong endMs)
                || startMs < previousStartMs || endMs < previousEndMs || startMs < segment.StartMs
                || endMs > segment.EndMs || endMs <= startMs) return false;
            int characterStart = boundaries[(int)start], characterEnd = boundaries[(int)end];
            mapped.Add(new(characterStart, characterEnd - characterStart, startMs, endMs));
            previousEnd = characterEnd;
            previousStartMs = startMs;
            previousEndMs = endMs;
        }
        if (!OnlySeparators(segment.Text.AsSpan(previousEnd))) return false;
        string description = "模型词起止时间（约 80 毫秒发射帧网格，未做强制对齐或精度验收；历史运行库指纹已记录）。";
        result = new(TranscriptTimingStatus.Words, description, mapped, []);
        return true;
    }

    private static bool TryTokens(TranscriptSegment segment, SourceEvidence source, JsonElement value,
        int[] boundaries, string hash, bool secondPass, out TranscriptTimingEvidence? result)
    {
        result = null;
        if (value.ValueKind != JsonValueKind.Object
            || !String(value, "timing_method", out string method) || method != "sherpa_backend_token_start"
            || !String(value, "source_run_id", out string runId) || runId != source.RunId
            || !UInt(value, "source_segment_id", out ulong segmentId) || segmentId != segment.Id
            || !UInt(value, "source_segment_start_ms", out ulong start) || start != segment.StartMs
            || !UInt(value, "source_segment_end_ms", out ulong end) || end != segment.EndMs
            || !UInt(value, "recognizer_segment_revision", out ulong revision) || revision != segment.Revision
            || !String(value, "raw_text", out string rawText) || rawText != segment.Text
            || rawText.Contains('\uFFFD')
            || !String(value, "raw_text_sha256", out string textHash) || !textHash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            || !Property(value, "tokens", out JsonElement tokens) || tokens.ValueKind != JsonValueKind.Array
            || tokens.GetArrayLength() is 0 or > 10000) return false;
        if (secondPass && (!String(value, "alignment_run_id", out string alignmentRun) || string.IsNullOrWhiteSpace(alignmentRun)
            || !String(value, "alignment_model_id", out string modelId) || modelId != source.ModelId
            || !String(value, "alignment_model_sha256", out string modelHash)
            || !modelHash.Equals(source.ModelHash, StringComparison.OrdinalIgnoreCase)
            || !String(value, "source_asset_id", out string asset) || asset != source.AssetId
            || !UInt(value, "source_audio_stream_index", out ulong stream) || stream != source.StreamIndex
            || !Object(value, "source_media_fingerprint", out JsonElement fingerprint)
            || !Fingerprint(fingerprint, out string mediaHash, out ulong size)
            || !mediaHash.Equals(source.MediaHash, StringComparison.OrdinalIgnoreCase) || size != source.MediaSize)) return false;
        int cursor = 0, byteCursor = 0;
        ulong previousStart = segment.StartMs;
        var mapped = new List<PlaybackTokenStart>(tokens.GetArrayLength());
        foreach (JsonElement token in tokens.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Object || !String(token, "token", out string text) || text.Length == 0
                || !UInt(token, "start_ms", out ulong startMs) || startMs < previousStart
                || startMs < segment.StartMs || startMs >= segment.EndMs
                || text.Length > segment.Text.Length - cursor
                || !segment.Text.AsSpan(cursor, text.Length).SequenceEqual(text.AsSpan())) return false;
            // Exact UTF-8 boundaries matter even when a token contains a surrogate pair.
            int byteEnd = byteCursor + Encoding.UTF8.GetByteCount(text);
            if (byteCursor >= boundaries.Length || byteEnd >= boundaries.Length
                || boundaries[byteCursor] != cursor || boundaries[byteEnd] != cursor + text.Length) return false;
            mapped.Add(new(cursor, text.Length, startMs));
            cursor += text.Length;
            byteCursor = byteEnd;
            previousStart = startMs;
        }
        if (cursor != segment.Text.Length) return false;
        result = new(TranscriptTimingStatus.TokenStarts,
            (secondPass ? "二次识别" : "识别") + " token 的实际起点；未记录词尾，不能用来高亮词的持续时间。", [], mapped);
        return true;
    }

    private static bool TryBoundaries(string text, out int[] boundaries, out byte[] bytes)
    {
        boundaries = []; bytes = [];
        if (text is null) return false;
        try { bytes = new UTF8Encoding(false, true).GetBytes(text); }
        catch (EncoderFallbackException) { return false; }
        if (bytes.Length > 100_000) return false;
        boundaries = new int[bytes.Length + 1];
        Array.Fill(boundaries, -1);
        int byteOffset = 0, characterOffset = 0;
        boundaries[0] = 0;
        while (characterOffset < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(characterOffset), out Rune rune, out int consumed) != OperationStatus.Done) return false;
            byteOffset += rune.Utf8SequenceLength;
            characterOffset += consumed;
            boundaries[byteOffset] = characterOffset;
        }
        return true;
    }

    private static bool OnlySeparators(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out Rune rune, out int consumed) != OperationStatus.Done) return false;
            int value = rune.Value;
            if (!Rune.IsWhiteSpace(rune) && !(value is >= 33 and <= 47 or >= 58 and <= 64 or >= 91 and <= 96 or >= 123 and <= 126)
                && !(value <= char.MaxValue && "，。、；：！？（）【】《》〈〉“”‘’…—·".Contains((char)value))) return false;
            text = text[consumed..];
        }
        return true;
    }

    private static TranscriptTimingEvidence? Observation(TranscriptSegment segment)
    {
        if (segment.Extra is null) return null;
        bool hasWordObservation = segment.Extra.TryGetValue("word_timing_observation_v1", out JsonElement observation)
            && observation.ValueKind == JsonValueKind.Object;
        if (!hasWordObservation && (!segment.Extra.TryGetValue("second_pass_token_observation_v1", out observation)
            || observation.ValueKind != JsonValueKind.Object)) return null;
        string reason = String(observation, "reason", out string message) ? message : "缺少精确映射";
        if (Object(observation, "backend_observation", out JsonElement inner)) observation = inner;
        string recognized = String(observation, "recognizer_text", out string text) ? text : "";
        if (recognized.Length > 300) recognized = recognized[..300] + "…";
        if (reason.Length > 300) reason = reason[..300] + "…";
        var preview = new List<string>();
        string collectionName = hasWordObservation ? "words" : "tokens";
        if (Property(observation, collectionName, out JsonElement tokens) && tokens.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in tokens.EnumerateArray().Take(30))
            {
                if (!String(item, hasWordObservation ? "word" : "token", out string token)) continue;
                if (token.Length > 40) token = token[..40] + "…";
                string key = hasWordObservation ? "start_ms" : "relative_seconds";
                string seconds = Property(item, key, out JsonElement time) && time.ValueKind == JsonValueKind.Number
                    ? time.GetRawText() + (hasWordObservation ? "ms" : "s") : "无起点";
                preview.Add(token + "(" + seconds + ")");
            }
            if (tokens.GetArrayLength() > 30) preview.Add("…");
        }
        string detail = "未映射模型观察（不用于同步）：" + reason
            + (recognized.Length == 0 ? "" : "；模型文字：" + recognized)
            + (preview.Count == 0 ? "" : hasWordObservation ? "；前 30 个模型词和媒体起点：" + string.Join("、", preview)
                : "；前 30 个 token 和相对起点：" + string.Join("、", preview));
        return new(TranscriptTimingStatus.Unmapped, detail, [], []);
    }

    private static TranscriptTimingEvidence WithUnmappedWordObservation(TranscriptSegment segment, TranscriptTimingEvidence timing)
    {
        if (segment.Extra?.TryGetValue("word_timing_observation_v1", out JsonElement raw) != true
            || !String(raw, "mapping_status", out string status) || status != "unmapped") return timing;
        TranscriptTimingEvidence? observation = Observation(segment);
        return observation is null ? timing : timing with { Description = timing.Description + " " + observation.Description };
    }

    private static bool Fingerprint(JsonElement value, out string hash, out ulong size)
    {
        hash = ""; size = 0;
        return String(value, "sha256", out hash) && IsHash(hash) && UInt(value, "size_bytes", out size) && size <= long.MaxValue;
    }
    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static bool OptionalFalse(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        bool found = false;
        foreach (JsonProperty item in value.EnumerateObject())
        {
            if (item.Name != name) continue;
            if (found || item.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)) return false;
            found = true;
        }
        return true;
    }
    private static bool IsKnownRecognitionModel(string id, string hash)
    {
        string? expected = id switch
        {
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17" => "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51",
            "sherpa-onnx-paraformer-zh-small-2024-03-09" => "3ef6c19369b912f7caf3cef8e545c5ccd1a33d9d7ec792a46668dc41c4b229ec",
            "sherpa-onnx-paraformer-zh-2024-03-09" => "90bc03034ae1bef9575f8cc798cd1519c8be8aa9e8b458a033e32017ff4d584c",
            "sherpa-onnx-streaming-zipformer-zh-14M-2023-02-23" => "1c556ea57cec304e55ec4b72e52c1cc098bb01476ed7d90f3de939fe126487b1",
            "sherpa-onnx-streaming-zipformer-multi-zh-hans-2023-12-12" => "1870fad66d2d7b0d9ea8045859ddd32621d505d363b3242a9de13183809751cb",
            "sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30" => "5ac51e27981bb4dab01bb9be4958453ba50c3b61c063ddda0eab23fd3671aa4f",
            _ => null
        };
        return expected is not null && expected.Equals(hash, StringComparison.OrdinalIgnoreCase);
    }
    private static bool Property(JsonElement value, string name, out JsonElement result)
    {
        result = default;
        if (value.ValueKind != JsonValueKind.Object) return false;
        bool found = false;
        foreach (JsonProperty item in value.EnumerateObject())
        {
            if (item.Name != name) continue;
            if (found) return false;
            found = true; result = item.Value;
        }
        return found;
    }
    private static bool Object(JsonElement value, string name, out JsonElement result)
        => Property(value, name, out result) && result.ValueKind == JsonValueKind.Object;
    private static bool String(JsonElement value, string name, out string result)
    {
        result = "";
        if (!Property(value, name, out JsonElement item) || item.ValueKind != JsonValueKind.String) return false;
        result = item.GetString() ?? "";
        return true;
    }
    private static bool UInt(JsonElement value, string name, out ulong result)
    {
        result = 0;
        return Property(value, name, out JsonElement item) && item.ValueKind == JsonValueKind.Number && item.TryGetUInt64(out result);
    }
}
