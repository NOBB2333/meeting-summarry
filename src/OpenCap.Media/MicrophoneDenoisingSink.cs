namespace OpenCap.Media;

/// <summary>
/// Applies microphone conditioning while compensating its look-ahead delay. A gap
/// drains the preceding samples and resets the filter, so no speech crosses a gap.
/// Call <see cref="Complete"/> before completing the underlying sink.
/// </summary>
public sealed class MicrophoneDenoisingSink(IInterleavedAudioSink sink, Func<bool> enabled) : IInterleavedAudioSink
{
    private readonly float[] _buffer = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock * 2];
    private MicrophoneDenoiser? _denoiser;
    private long _accepted;
    private long _denoisedFrames;
    private int _discard;
    private bool _complete;

    // The timeline tracks input rather than the delayed physical output.
    public long AcceptedFrames => _accepted;
    public long DenoisedFrames => _denoisedFrames;
    /// <summary>Eligibility of the next captured block, assigned on the serial encoder thread.</summary>
    public bool SourceEligible { get; set; } = true;

    /// <summary>Flushes and resets processing at an input-device boundary, even without a gap.</summary>
    public void ResetSegment()
    {
        if (_complete) throw new InvalidOperationException("麦克风处理已结束。");
        FinishSegment();
    }

    public void AppendSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        if (_complete) throw new InvalidOperationException("麦克风处理已结束。");
        if ((interleaved.Length & 1) != 0 || interleaved.Length == 0 || interleaved.Length > _buffer.Length)
            throw new ArgumentException("麦克风采样块长度无效。", nameof(interleaved));
        if (startSample != _accepted) throw new InvalidDataException("麦克风处理的时间轴不连续。");
        long end = checked(_accepted + interleaved.Length / 2);
        bool process = SourceEligible && enabled();
        if (!process && _denoiser is not null) FinishSegment();
        if (process && _denoiser is null)
        {
            _denoiser = new MicrophoneDenoiser();
            _discard = MicrophoneDenoiser.LatencyFrames;
        }
        interleaved.CopyTo(_buffer);
        Span<float> samples = _buffer.AsSpan(0, interleaved.Length);
        if (_denoiser is not null)
        {
            ProcessAndWrite(samples);
            _denoisedFrames = checked(_denoisedFrames + interleaved.Length / 2);
        }
        else WriteLimited(samples);
        _accepted = end;
    }

    public void AppendSilence(int frames, long startSample)
    {
        if (_complete) throw new InvalidOperationException("麦克风处理已结束。");
        if (frames <= 0 || startSample != _accepted) throw new InvalidDataException("麦克风缺口的时间轴无效。");
        long end = checked(_accepted + frames);
        FinishSegment();
        sink.AppendSilence(frames, sink.AcceptedFrames);
        _accepted = end;
    }

    public void Complete()
    {
        if (_complete) return;
        FinishSegment();
        if (sink.AcceptedFrames != _accepted) throw new InvalidDataException("麦克风处理结束时采样数不一致。");
        _complete = true;
        Array.Clear(_buffer);
    }

    public void ClearBuffers()
    {
        Array.Clear(_buffer);
        _denoiser?.ClearBuffers();
        _denoiser = null;
    }

    private void FinishSegment()
    {
        MicrophoneDenoiser? denoiser = _denoiser;
        if (denoiser is null) return;
        Span<float> tail = _buffer.AsSpan(0, MicrophoneDenoiser.LatencyFrames * 2);
        tail.Clear();
        ProcessAndWrite(tail);
        denoiser.ClearBuffers();
        _denoiser = null;
        _discard = 0;
        if (sink.AcceptedFrames != _accepted) throw new InvalidDataException("麦克风延迟补偿后的采样数不一致。");
    }

    private void ProcessAndWrite(Span<float> samples)
    {
        _denoiser!.Process(samples);
        int frames = samples.Length / 2;
        int skipped = Math.Min(_discard, frames);
        _discard -= skipped;
        if (skipped < frames) WriteLimited(samples[(skipped * 2)..]);
    }

    private void WriteLimited(Span<float> samples)
    {
        for (int i = 0; i < samples.Length; i++) samples[i] = TimestampedStereoMixer.SoftLimit(samples[i]);
        sink.AppendSamples(samples, sink.AcceptedFrames);
    }
}
