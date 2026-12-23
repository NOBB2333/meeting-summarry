using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>Resamples interleaved float PCM without per-block allocations.</summary>
public sealed unsafe class StreamingPcmResampler : IDisposable
{
    private readonly int _inputChannels;
    private readonly int _outputChannels;
    private SwrContext* _context;
    private bool _flushing;
    private bool _drained;
    private bool _disposed;

    public StreamingPcmResampler(int inputSampleRate, int inputChannels, int outputSampleRate = 48_000, int outputChannels = 2)
    {
        if (inputSampleRate is < 8_000 or > 192_000) throw new ArgumentOutOfRangeException(nameof(inputSampleRate));
        if (inputChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(inputChannels));
        if (outputSampleRate is < 8_000 or > 192_000) throw new ArgumentOutOfRangeException(nameof(outputSampleRate));
        if (outputChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(outputChannels));
        _inputChannels = inputChannels;
        _outputChannels = outputChannels;
        FfmpegVideoProbe.Initialize();
        if (ffmpeg.swresample_version() >> 16 != 7) throw new InvalidOperationException("FFmpeg 音频重采样库 ABI 与 9.x 不一致。");
        AVChannelLayout input = default, output = default;
        SwrContext* context = null;
        try
        {
            ffmpeg.av_channel_layout_default(&input, inputChannels);
            ffmpeg.av_channel_layout_default(&output, outputChannels);
            FfmpegVideoProbe.Check(ffmpeg.swr_alloc_set_opts2(&context, &output, AVSampleFormat.AV_SAMPLE_FMT_FLT,
                outputSampleRate, &input, AVSampleFormat.AV_SAMPLE_FMT_FLT, inputSampleRate, 0, null), "创建音频重采样器");
            if (context is null) throw new OutOfMemoryException();
            if (inputChannels == 1 && outputChannels == 2)
            {
                double* matrix = stackalloc double[2] { 1, 1 };
                FfmpegVideoProbe.Check(ffmpeg.swr_set_matrix(context, matrix, 1), "设置单声道映射");
            }
            else if (inputChannels == 2 && outputChannels == 1)
            {
                double* matrix = stackalloc double[2] { 0.5, 0.5 };
                FfmpegVideoProbe.Check(ffmpeg.swr_set_matrix(context, matrix, 2), "设置单声道混合");
            }
            FfmpegVideoProbe.Check(ffmpeg.swr_init(context), "初始化音频重采样器");
            _context = context;
            context = null;
        }
        finally
        {
            if (context is not null) ffmpeg.swr_free(&context);
            ffmpeg.av_channel_layout_uninit(&input);
            ffmpeg.av_channel_layout_uninit(&output);
        }
    }

    public int GetOutputCapacity(int inputFrames)
    {
        ThrowIfDisposed();
        if (inputFrames < 0) throw new ArgumentOutOfRangeException(nameof(inputFrames));
        int result = ffmpeg.swr_get_out_samples(_context, inputFrames);
        FfmpegVideoProbe.Check(result, "计算音频重采样缓冲区");
        return result;
    }

    /// <returns>Number of output frames written.</returns>
    public int Convert(ReadOnlySpan<float> input, Span<float> output)
    {
        ThrowIfDisposed();
        if (_flushing) throw new InvalidOperationException("重采样器已经开始结束，不能再提交音频。");
        if (input.Length % _inputChannels != 0) throw new ArgumentException("输入采样数与声道数不匹配。", nameof(input));
        if (output.Length % _outputChannels != 0) throw new ArgumentException("输出采样数与声道数不匹配。", nameof(output));
        int frames = input.Length / _inputChannels;
        if (frames == 0) return 0;
        if (output.Length / _outputChannels < GetOutputCapacity(frames)) throw new ArgumentException("输出缓冲区太小。", nameof(output));
        foreach (float sample in input)
            if (!float.IsFinite(sample)) throw new ArgumentException("输入音频包含无效采样。", nameof(input));
        fixed (float* source = input, destination = output)
        {
            byte** inputPlanes = stackalloc byte*[1] { (byte*)source };
            byte** outputPlanes = stackalloc byte*[1] { (byte*)destination };
            int result = ffmpeg.swr_convert(_context, outputPlanes, output.Length / _outputChannels, inputPlanes, frames);
            FfmpegVideoProbe.Check(result, "重采样音频");
            return result;
        }
    }

    /// <summary>Drains buffered samples. Repeat until it returns zero; no further input is accepted.</summary>
    public int Flush(Span<float> output)
    {
        ThrowIfDisposed();
        if (output.Length % _outputChannels != 0) throw new ArgumentException("输出采样数与声道数不匹配。", nameof(output));
        if (_drained) return 0;
        if (output.Length / _outputChannels < GetOutputCapacity(0)) throw new ArgumentException("输出缓冲区太小。", nameof(output));
        _flushing = true;
        fixed (float* destination = output)
        {
            byte** planes = stackalloc byte*[1] { (byte*)destination };
            int result = ffmpeg.swr_convert(_context, planes, output.Length / _outputChannels, null, 0);
            FfmpegVideoProbe.Check(result, "结束音频重采样");
            if (result == 0) _drained = true;
            return result;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_context is not null) { SwrContext* context = _context; ffmpeg.swr_free(&context); _context = null; }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
