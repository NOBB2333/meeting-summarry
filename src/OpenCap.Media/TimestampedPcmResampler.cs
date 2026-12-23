namespace OpenCap.Media;

/// <summary>
/// Resamples timestamped planar microphone blocks into the shared 48 kHz timeline. A timestamp
/// discontinuity closes the current resampling segment so delayed samples cannot cross the gap.
/// </summary>
public sealed class TimestampedPcmResampler : IDisposable
{
    private readonly int _inputRate;
    private readonly int _inputChannels;
    private readonly AudioTimelineAssembler _timeline;
    private readonly float[] _input;
    private readonly float[] _output;
    private readonly float[] _left = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private readonly float[] _right = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private StreamingPcmResampler? _converter;
    private long _origin;
    private long _inputFrames;
    private long _outputFrames;
    private bool _disposed;

    public TimestampedPcmResampler(int inputRate, int inputChannels, AudioTimelineAssembler timeline)
    {
        if (inputRate is < 8_000 or > 192_000) throw new ArgumentOutOfRangeException(nameof(inputRate));
        if (inputChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(inputChannels));
        ArgumentNullException.ThrowIfNull(timeline);
        _inputRate = inputRate;
        _inputChannels = inputChannels;
        _timeline = timeline;
        _input = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock * inputChannels];
        int capacity = checked((int)Math.Ceiling(BoundedPlanarAudioQueue.MaximumFramesPerBlock * 48_000d / inputRate) + 512);
        _output = new float[capacity * 2];
    }

    public void Append(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long absoluteStartSample)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (left.Length is < 1 or > BoundedPlanarAudioQueue.MaximumFramesPerBlock || right.Length != left.Length)
            throw new ArgumentException("麦克风音频块长度无效。", nameof(left));
        if (absoluteStartSample < 0) throw new ArgumentOutOfRangeException(nameof(absoluteStartSample));
        if (_converter is not null)
        {
            long expected = checked(_origin + RescaleInputFrames(_inputFrames));
            long difference = checked(absoluteStartSample - expected);
            if (difference is < -2 or > 2) FlushSegment();
        }
        if (_converter is null)
        {
            _converter = new StreamingPcmResampler(_inputRate, _inputChannels);
            _origin = absoluteStartSample;
            _inputFrames = 0;
            _outputFrames = 0;
        }
        for (int index = 0; index < left.Length; index++)
        {
            float l = float.IsFinite(left[index]) ? left[index] : 0;
            float r = float.IsFinite(right[index]) ? right[index] : 0;
            _input[index * _inputChannels] = l;
            if (_inputChannels == 2) _input[index * 2 + 1] = r;
        }
        int count = _converter.Convert(_input.AsSpan(0, left.Length * _inputChannels), _output);
        Emit(count);
        _inputFrames = checked(_inputFrames + left.Length);
    }

    /// <summary>Drains any delayed samples before an idle interval or a capture stop.</summary>
    public void FlushSegment()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_converter is null) return;
        int count;
        while ((count = _converter.Flush(_output)) > 0) Emit(count);
        _converter.Dispose();
        _converter = null;
    }

    private void Emit(int frames)
    {
        for (int offset = 0; offset < frames; offset += _left.Length)
        {
            int count = Math.Min(_left.Length, frames - offset);
            for (int index = 0; index < count; index++)
            {
                _left[index] = _output[2 * (offset + index)];
                _right[index] = _output[2 * (offset + index) + 1];
            }
            _timeline.Append(_left.AsSpan(0, count), _right.AsSpan(0, count), checked(_origin + _outputFrames));
            _outputFrames = checked(_outputFrames + count);
        }
    }

    private long RescaleInputFrames(long frames)
        => checked((long)(((Int128)frames * 48_000 + _inputRate / 2) / _inputRate));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _converter?.Dispose();
        _converter = null;
        Array.Clear(_input);
        Array.Clear(_output);
        Array.Clear(_left);
        Array.Clear(_right);
    }
}
