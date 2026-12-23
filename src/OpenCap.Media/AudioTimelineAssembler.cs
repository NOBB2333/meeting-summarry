using OpenCap.Core.Recording;

namespace OpenCap.Media;

public interface IInterleavedAudioSink
{
    long AcceptedFrames { get; }
    void AppendSamples(ReadOnlySpan<float> interleaved, long startSample);
    void AppendSilence(int frames, long startSample);
}

/// <summary>Turns timestamped 48 kHz planar stereo blocks into contiguous output and records missing ranges.</summary>
public sealed class AudioTimelineAssembler(IInterleavedAudioSink sink, bool applySoftLimiter = false)
{
    private const int MaximumGapSamples = 60 * FfmpegFragmentedM4aWriter.SampleRate;
    private const int MaximumRecordedGaps = 64;
    private readonly float[] _interleaved = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock * 2];
    private readonly List<AudioGapRange> _gaps = [];
    private readonly List<AudioGapRange> _samples = [];
    private long _origin = -1;
    private long _gapFrames;
    private long _overlapFrames;
    private long _gapCount;
    private long _lastGapEnd = -1;
    private int _lastGapIndex = -1;
    private bool _sampleListTruncated;

    public long Origin => _origin;
    public long GapFrames => _gapFrames;
    public long GapCount => _gapCount;
    public long OverlapFrames => _overlapFrames;
    public IReadOnlyList<AudioGapRange> RecordedGaps => _gaps;
    public bool GapListTruncated => _gapCount > _gaps.Count;
    /// <summary>Ranges submitted as captured PCM, excluding explicitly inserted silence.</summary>
    public IReadOnlyList<AudioGapRange> RecordedSamples => _samples;
    public bool SampleListTruncated => _sampleListTruncated;

    /// <summary>Snapshots what the stopped assembler observed, without asserting upstream continuity.</summary>
    public AudioFragmentEvidence CreateIncompleteEvidence(string source, bool rangesCommittedToMedia)
    {
        long end = sink.AcceptedFrames;
        static AudioGapRange[] Clip(List<AudioGapRange> ranges, long end)
            => ranges.Where(range => range.StartSample < end)
                .Select(range => new AudioGapRange(range.StartSample, Math.Min(range.EndSample, end))).ToArray();
        return new AudioFragmentEvidence
        {
            Source = source,
            TimelineFrames = end,
            TimelineRangesCommitted = rangesCommittedToMedia,
            RangesCommittedToMedia = rangesCommittedToMedia,
            UpstreamContinuityKnown = false,
            Samples = Clip(_samples, end),
            SamplesTruncated = _sampleListTruncated || _samples.Any(range => range.EndSample > end),
            Gaps = Clip(_gaps, end),
            GapsTruncated = GapListTruncated || _gaps.Any(range => range.EndSample > end)
        };
    }

    public void ClearBuffers() => Array.Clear(_interleaved);

    /// <summary>Anchors a source with a known initial sample position, including a possible leading gap.</summary>
    public void StartAt(long absoluteStartSample)
    {
        if (absoluteStartSample < 0) throw new ArgumentOutOfRangeException(nameof(absoluteStartSample));
        if (_origin >= 0 || sink.AcceptedFrames != 0) throw new InvalidOperationException("音频时间轴已经开始。");
        _origin = absoluteStartSample;
    }

    public void Append(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long absoluteStartSample)
    {
        if (left.Length is < 1 or > BoundedPlanarAudioQueue.MaximumFramesPerBlock || right.Length != left.Length)
            throw new ArgumentException("音频块的双声道长度无效。", nameof(left));
        if (absoluteStartSample < 0 || absoluteStartSample > long.MaxValue - left.Length)
            throw new ArgumentOutOfRangeException(nameof(absoluteStartSample));
        if (_origin < 0) _origin = absoluteStartSample;
        long position = checked(absoluteStartSample - _origin);
        long difference = checked(position - sink.AcceptedFrames);
        int skip = 0;
        if (difference > 1) FillGap(difference);
        else if (difference < -1)
        {
            skip = (int)Math.Min(-difference, left.Length);
            _overlapFrames = checked(_overlapFrames + skip);
        }
        int count = left.Length - skip;
        if (count == 0) return;
        for (int index = 0; index < count; index++)
        {
            float leftSample = left[index + skip], rightSample = right[index + skip];
            _interleaved[2 * index] = applySoftLimiter ? TimestampedStereoMixer.SoftLimit(leftSample) : float.IsFinite(leftSample) ? leftSample : 0;
            _interleaved[2 * index + 1] = applySoftLimiter ? TimestampedStereoMixer.SoftLimit(rightSample) : float.IsFinite(rightSample) ? rightSample : 0;
        }
        long start = sink.AcceptedFrames;
        sink.AppendSamples(_interleaved.AsSpan(0, count * 2), start);
        long end = checked(start + count);
        if (sink.AcceptedFrames != end) throw new InvalidDataException("音频接收器未确认完整采样块。");
        if (_samples.Count > 0 && _samples[^1].EndSample == start)
            _samples[^1] = new AudioGapRange(_samples[^1].StartSample, end);
        else if (_samples.Count < MaximumRecordedGaps) _samples.Add(new AudioGapRange(start, end));
        else _sampleListTruncated = true;
    }

    /// <summary>Fills a missing tail up to the stop time; no unrecorded audio is presented as captured.</summary>
    public void FinishAt(long absoluteEndSample)
    {
        if (_origin < 0) throw new InvalidOperationException("没有收到系统音频采样。");
        if (absoluteEndSample < _origin) throw new ArgumentOutOfRangeException(nameof(absoluteEndSample));
        long target = absoluteEndSample - _origin;
        long remaining = checked(target - sink.AcceptedFrames);
        if (remaining < -1) throw new InvalidDataException("停止时间早于已接收的音频。");
        if (remaining > 1) FillGap(remaining);
    }

    /// <summary>Fills missing data up to a conservative media-clock position while capture is idle.</summary>
    public void AdvanceTo(long absoluteEndSample)
    {
        if (_origin < 0 || absoluteEndSample <= _origin) return;
        long remaining = checked(absoluteEndSample - _origin - sink.AcceptedFrames);
        if (remaining > 1) FillGap(remaining);
    }

    /// <summary>Applies an explicit device-reported gap, including a single missing frame.</summary>
    public void AdvanceToGapEnd(long absoluteEndSample)
    {
        if (_origin < 0 || absoluteEndSample <= _origin) return;
        long remaining = checked(absoluteEndSample - _origin - sink.AcceptedFrames);
        if (remaining > 0) FillGap(remaining);
    }

    private void FillGap(long frames)
    {
        if (frames > MaximumGapSamples) throw new InvalidDataException("音频缺口超过一分钟，不能安全推断时间轴。");
        long start = sink.AcceptedFrames;
        long end = checked(start + frames);
        _gapFrames = checked(_gapFrames + frames);
        if (_lastGapEnd == start)
        {
            if (_lastGapIndex >= 0) _gaps[_lastGapIndex] = new AudioGapRange(_gaps[_lastGapIndex].StartSample, end);
        }
        else
        {
            _gapCount = checked(_gapCount + 1);
            if (_gaps.Count < MaximumRecordedGaps) { _lastGapIndex = _gaps.Count; _gaps.Add(new AudioGapRange(start, end)); }
            else _lastGapIndex = -1;
        }
        _lastGapEnd = end;
        while (frames > 0)
        {
            int count = (int)Math.Min(frames, FfmpegFragmentedM4aWriter.SampleRate);
            sink.AppendSilence(count, sink.AcceptedFrames);
            frames -= count;
        }
    }
}
