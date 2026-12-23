using System.Diagnostics;

namespace OpenCap.Media;

public enum AudioReplayFault { None, Silence, DropBlock }
public sealed record AudioReplayGap(long StartSample, long EndSample, string Kind);

/// <summary>
/// Diagnostics of decoded mono 16 kHz PCM only. Timing, gaps and injected faults are observations at the
/// decoder output; they do not measure real capture, recognition, playback, or a remote service.
/// </summary>
public sealed record AudioReplayMeasurements(DecodedAudioInfo Audio, string Fault, bool InjectionApplied,
    long DecodedBlocks, long AcceptedSamples, long DroppedSamples, long NonFiniteSamples,
    double Rms, double Peak, long? MediaEndSample, long UnanchoredBlocks, long OutOfOrderBlocks,
    long GapCount, bool GapsTruncated, AudioReplayGap[] Gaps, long DecodeElapsedStopwatchTicks,
    long StopwatchFrequency);

public static class AudioReplayDiagnostics
{
    private const int Rate = 16_000;
    private const int MaxGaps = 4096;

    /// <summary>The caller owns the source; no sample, path or speech text is returned.</summary>
    public static AudioReplayMeasurements Decode(Stream source, int? streamIndex, AudioReplayFault fault,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(fault)) throw new ArgumentOutOfRangeException(nameof(fault));
        cancellationToken.ThrowIfCancellationRequested();
        long blocks = 0, accepted = 0, dropped = 0, nonFinite = 0, gapCount = 0, unordered = 0, unanchored = 0;
        long? previousStart = null, previousEnd = null, mediaEnd = null;
        double squared = 0, peak = 0;
        bool injected = false;
        var gaps = new List<AudioReplayGap>();
        void Gap(long start, long end, string kind)
        {
            gapCount = checked(gapCount + 1);
            if (gaps.Count < MaxGaps) gaps.Add(new AudioReplayGap(start, end, kind));
        }
        long started = Stopwatch.GetTimestamp();
        DecodedAudioInfo info = FfmpegAudioDecoder.DecodeStrict(source, streamIndex, block =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                blocks = checked(blocks + 1);
                long end = checked(block.StartSample + block.Samples.LongLength);
                if (block.TimelineAnchored && block.StartSample >= 0)
                {
                    if (previousStart is long priorStart && block.StartSample < priorStart) unordered = checked(unordered + 1);
                    // Ignore gaps of at most 1 ms; container timestamp quantization may be larger.
                    if (previousEnd is long priorEnd && block.StartSample > priorEnd && block.StartSample - priorEnd > Rate / 1000)
                        Gap(priorEnd, block.StartSample, "observed_discontinuity");
                    previousStart = block.StartSample;
                    previousEnd = previousEnd is long prior ? Math.Max(prior, end) : end;
                    mediaEnd = mediaEnd is long oldEnd ? Math.Max(oldEnd, end) : end;
                }
                else
                {
                    unanchored = checked(unanchored + 1);
                    previousStart = previousEnd = null;
                }
                if (fault == AudioReplayFault.DropBlock && !injected && (block.StartSample >= Rate / 2 || blocks == 3))
                {
                    injected = true;
                    dropped = checked(dropped + block.Samples.LongLength);
                    if (block.TimelineAnchored && block.StartSample >= 0 && end > block.StartSample)
                        Gap(block.StartSample, end, "simulated_drop");
                    return;
                }
                foreach (float raw in block.Samples)
                {
                    bool finite = float.IsFinite(raw);
                    if (!finite) nonFinite = checked(nonFinite + 1);
                    double value = fault == AudioReplayFault.Silence || !finite ? 0 : Math.Clamp(raw, -1.0f, 1.0f);
                    squared += value * value;
                    peak = Math.Max(peak, Math.Abs(value));
                    accepted = checked(accepted + 1);
                }
                if (fault == AudioReplayFault.Silence && block.Samples.Length > 0) injected = true;
            }
            finally { Array.Clear(block.Samples); }
        }, cancellationToken);
        long elapsed = Stopwatch.GetTimestamp() - started;
        if (info.SampleCount != checked(accepted + dropped)) throw new InvalidDataException("解码样本计数不一致，诊断已丢弃。");
        return new AudioReplayMeasurements(info, fault switch
        {
            AudioReplayFault.None => "none",
            AudioReplayFault.Silence => "silence",
            AudioReplayFault.DropBlock => "drop_block",
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        }, injected, blocks, accepted, dropped, nonFinite, accepted == 0 ? 0 : Math.Sqrt(squared / accepted), peak,
            mediaEnd, unanchored, unordered, gapCount, gapCount > gaps.Count, [.. gaps], elapsed, Stopwatch.Frequency);
    }
}
