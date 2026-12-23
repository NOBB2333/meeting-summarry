using FFmpeg.AutoGen.Abstractions;
using System.Diagnostics;

namespace OpenCap.Media;

/// <summary>A bounded block of interleaved floating-point samples on the container timeline.</summary>
public sealed record DecodedAudioBlock(long StartSample, int Generation, bool TimelineAnchored, float[] Samples);
public sealed record DecodedAudioInfo(int StreamIndex, int InputSampleRate, int InputChannels, long SampleCount,
    bool ContainerOriginKnown, int Discontinuities,
    string TimelinePolicy = "opencap4_resampled_discontinuities_v1", long TimestampQuantumSamples = 0,
    bool TimestampsComplete = false, bool LegacyTimelineCompatible = false);
/// <summary>Samples delivered to the consumer; the total is an estimate from media metadata, when available.</summary>
public sealed record DecodedAudioProgress(long ProcessedSamples, long? EstimatedTotalSamples);

/// <summary>
/// Decodes one explicit FFmpeg container stream, or the default when none is requested.
/// The caller owns the input and must discard any blocks delivered before an error.
/// </summary>
public static unsafe class FfmpegAudioDecoder
{
    public const string LegacyTimelinePolicy = "opencap4_resampled_discontinuities_v1";
    public const string StrictTimelinePolicy = "opencap4_strict_timestamp_v1";
    private const int MaxFrameSamples = 1_000_000;
    private const int MaxOutputSamples = 1_000_000;

    private struct State
    {
        public SwrContext* Resampler;
        public AVChannelLayout InputLayout;
        public int InputRate;
        public AVSampleFormat InputFormat;
        public long Cursor;
        public long Total;
        public int Generation;
        public bool First;
        public bool TimelineAnchored;
        public int OutputRate;
        public int OutputChannels;
        public bool Strict;
        public bool LegacyTimelineCompatible;
        public StrictAudioTimestampTracker? StrictTracker;
        public int StrictTimeBaseNumerator, StrictTimeBaseDenominator;
    }

    public static DecodedAudioInfo Decode(Stream source, int? streamIndex, Action<DecodedAudioBlock> accept,
        CancellationToken cancellationToken = default, Action<DecodedAudioProgress>? progress = null)
        => DecodeCore(source, streamIndex, 16_000, 1, accept, cancellationToken, progress, strict: false);

    /// <summary>
    /// Retains signed relative PTS and separates discontinuities exceeding timestamp quantization.
    /// Existing file transcription keeps its original timeline policy through <see cref="Decode"/>.
    /// </summary>
    public static DecodedAudioInfo DecodeStrict(Stream source, int? streamIndex, Action<DecodedAudioBlock> accept,
        CancellationToken cancellationToken = default, Action<DecodedAudioProgress>? progress = null)
        => DecodeCore(source, streamIndex, 16_000, 1, accept, cancellationToken, progress, strict: true);

    /// <summary>Decodes 48 kHz interleaved stereo; sample positions and counts remain frame-based.</summary>
    public static DecodedAudioInfo DecodeStereo(Stream source, int? streamIndex, Action<DecodedAudioBlock> accept,
        CancellationToken cancellationToken = default)
        => DecodeCore(source, streamIndex, 48_000, 2, accept, cancellationToken, null, strict: false);

    private static DecodedAudioInfo DecodeCore(Stream source, int? streamIndex, int outputRate, int outputChannels,
        Action<DecodedAudioBlock> accept, CancellationToken cancellationToken, Action<DecodedAudioProgress>? progress, bool strict)
    {
        ArgumentNullException.ThrowIfNull(accept);
        if (streamIndex < 0) throw new ArgumentOutOfRangeException(nameof(streamIndex));
        using var input = FfmpegInput.Open(source, cancellationToken);
        if (ffmpeg.swresample_version() >> 16 != 7) throw new InvalidOperationException("FFmpeg 音频重采样库 ABI 与 9.x 绑定不一致。");
        AVFormatContext* format = input.Format;
        int selected = streamIndex ?? ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
        if (selected < 0 || selected >= format->nb_streams || format->streams[selected]->index != selected
            || format->streams[selected]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO)
            throw new InvalidDataException("指定的容器流不存在或不是音频。");
        AVStream* stream = format->streams[selected];
        long? estimate = null;
        if (stream->duration > 0 && stream->duration != ffmpeg.AV_NOPTS_VALUE
            && stream->time_base.num > 0 && stream->time_base.den > 0)
        {
            long value = ffmpeg.av_rescale_q(stream->duration, stream->time_base, new AVRational { num = 1, den = outputRate });
            if (value > 0) estimate = value;
        }
        if (estimate is null && format->duration > 0 && format->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            long value = ffmpeg.av_rescale_q(format->duration, new AVRational { num = 1, den = 1_000_000 },
                new AVRational { num = 1, den = outputRate });
            if (value > 0) estimate = value;
        }
        long delivered = 0, lastReport = Stopwatch.GetTimestamp();
        Action<DecodedAudioBlock> output = accept;
        if (progress is not null)
        {
            progress(new DecodedAudioProgress(0, estimate));
            output = block =>
            {
                accept(block);
                delivered = checked(delivered + block.Samples.LongLength / outputChannels);
                if (Stopwatch.GetElapsedTime(lastReport) < TimeSpan.FromMilliseconds(250)) return;
                lastReport = Stopwatch.GetTimestamp();
                progress(new DecodedAudioProgress(delivered, estimate));
            };
        }
        AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
        if (decoder is null) throw new InvalidDataException("没有可用的音频解码器。");
        AVCodecContext* codec = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        var state = new State { First = true, OutputRate = outputRate, OutputChannels = outputChannels, Strict = strict,
            LegacyTimelineCompatible = strict };
        bool originKnown = format->start_time != ffmpeg.AV_NOPTS_VALUE;
        long origin = originKnown ? ffmpeg.av_rescale_q(format->start_time, new AVRational { num = 1, den = 1_000_000 },
            new AVRational { num = 1, den = outputRate }) : 0;
        try
        {
            codec = ffmpeg.avcodec_alloc_context3(decoder);
            if (codec is null) throw new OutOfMemoryException();
            input.Check(ffmpeg.avcodec_parameters_to_context(codec, stream->codecpar), "读取音频编码参数");
            codec->pkt_timebase = stream->time_base;
            input.Check(ffmpeg.avcodec_open2(codec, decoder, null), "打开音频解码器");
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null) throw new OutOfMemoryException();
            while (true)
            {
                int result = ffmpeg.av_read_frame(format, packet);
                input.ThrowIfFailed();
                if (result == ffmpeg.AVERROR_EOF) break;
                input.Check(result, "读取媒体包");
                try
                {
                    if (packet->stream_index != selected) continue;
                    int sent = ffmpeg.avcodec_send_packet(codec, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        Drain(input, codec, frame, stream, origin, originKnown, ref state, output, cancellationToken);
                        sent = ffmpeg.avcodec_send_packet(codec, packet);
                    }
                    input.Check(sent, "提交音频包");
                    Drain(input, codec, frame, stream, origin, originKnown, ref state, output, cancellationToken);
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(codec, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                Drain(input, codec, frame, stream, origin, originKnown, ref state, output, cancellationToken);
                flush = ffmpeg.avcodec_send_packet(codec, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) input.Check(flush, "结束音频解码");
            Drain(input, codec, frame, stream, origin, originKnown, ref state, output, cancellationToken);
            FlushResampler(ref state, output, cancellationToken);
            input.ThrowIfFailed();
            progress?.Invoke(new DecodedAudioProgress(delivered, estimate));
            return new DecodedAudioInfo(selected, state.InputRate, state.InputLayout.nb_channels, state.Total, originKnown, state.Generation,
                strict ? StrictTimelinePolicy : LegacyTimelinePolicy,
                strict ? state.StrictTracker?.TimestampQuantumSamples ?? long.MaxValue : 0,
                strict && state.StrictTracker is { TimestampsComplete: true }, strict && state.LegacyTimelineCompatible);
        }
        finally
        {
            ffmpeg.swr_free(&state.Resampler);
            ffmpeg.av_channel_layout_uninit(&state.InputLayout);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&codec);
        }
    }

    private static void Drain(FfmpegInput input, AVCodecContext* codec, AVFrame* frame, AVStream* stream,
        long origin, bool originKnown, ref State state, Action<DecodedAudioBlock> accept, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int result = ffmpeg.avcodec_receive_frame(codec, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            input.Check(result, "接收音频帧");
            try { ProcessFrame(frame, stream, origin, originKnown, ref state, accept, cancellationToken); }
            finally { ffmpeg.av_frame_unref(frame); }
        }
    }

    private static void ProcessFrame(AVFrame* frame, AVStream* stream, long origin, bool originKnown,
        ref State state, Action<DecodedAudioBlock> accept, CancellationToken cancellationToken)
    {
        if (frame->nb_samples == 0) return;
        if (frame->nb_samples < 0 || frame->nb_samples > MaxFrameSamples || frame->sample_rate <= 0
            || frame->ch_layout.nb_channels <= 0 || frame->ch_layout.nb_channels > 64 || frame->format < 0
            || frame->extended_data is null || frame->decode_error_flags != 0)
            throw new InvalidDataException("音频帧损坏或格式不受支持。");
        AVChannelLayout layout = default;
        try
        {
            if (frame->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
                ffmpeg.av_channel_layout_default(&layout, frame->ch_layout.nb_channels);
            else FfmpegVideoProbe.Check(ffmpeg.av_channel_layout_copy(&layout, &frame->ch_layout), "读取声道布局");
            if (state.Resampler is null)
            {
                state.InputRate = frame->sample_rate;
                state.InputFormat = (AVSampleFormat)frame->format;
                fixed (AVChannelLayout* stored = &state.InputLayout)
                    FfmpegVideoProbe.Check(ffmpeg.av_channel_layout_copy(stored, &layout), "保存声道布局");
                CreateResampler(ref state);
            }
            else
            {
                fixed (AVChannelLayout* stored = &state.InputLayout)
                    if (frame->sample_rate != state.InputRate || frame->format != (int)state.InputFormat
                        || ffmpeg.av_channel_layout_compare(stored, &layout) != 0)
                        throw new InvalidDataException("音频流中途改变了采样格式，暂不能安全转写。");
            }
        }
        finally { ffmpeg.av_channel_layout_uninit(&layout); }

        bool timestampKnown = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
            && stream->time_base.num > 0 && stream->time_base.den > 0;
        if (state.Strict)
        {
            // Best-effort timestamps can be inferred by FFmpeg from DTS. For
            // precision-sensitive consumers require the decoder's PTS itself.
            AVRational timeBase = frame->time_base.num > 0 && frame->time_base.den > 0
                ? frame->time_base : stream->time_base;
            if (state.StrictTracker is null)
            {
                state.StrictTimeBaseNumerator = timeBase.num;
                state.StrictTimeBaseDenominator = timeBase.den;
                state.StrictTracker = new StrictAudioTimestampTracker(state.InputRate, state.OutputRate, timeBase.num, timeBase.den);
            }
            else if ((Int128)timeBase.num * state.StrictTimeBaseDenominator != (Int128)state.StrictTimeBaseNumerator * timeBase.den)
                throw new InvalidDataException("音频帧时间基发生变化，严格时间轴不可用。");
            long? position = frame->pts != ffmpeg.AV_NOPTS_VALUE && timeBase.num > 0 && timeBase.den > 0
                ? checked(ffmpeg.av_rescale_q(frame->pts, timeBase,
                    new AVRational { num = 1, den = state.OutputRate }) - origin)
                : null;
            if (position is long strictPosition && timestampKnown)
            {
                long bestEffort = ffmpeg.av_rescale_q(frame->best_effort_timestamp, stream->time_base,
                    new AVRational { num = 1, den = state.OutputRate });
                long legacyPosition = Math.Max(0, checked(bestEffort - origin));
                if (Math.Abs((decimal)strictPosition - legacyPosition) > state.StrictTracker.AllowedDeviationSamples)
                    state.LegacyTimelineCompatible = false;
            }
            else state.LegacyTimelineCompatible = false;
            bool discontinuity = state.StrictTracker.Observe(position, frame->nb_samples);
            if (discontinuity)
            {
                FlushResampler(ref state, accept, cancellationToken);
                fixed (SwrContext** old = &state.Resampler) ffmpeg.swr_free(old);
                CreateResampler(ref state);
                state.Generation = checked(state.Generation + 1);
            }
            if (position is long knownPosition && (state.First || discontinuity)) state.Cursor = knownPosition;
            state.TimelineAnchored = position is not null && originKnown;
        }
        else if (timestampKnown)
        {
            long timestamp = ffmpeg.av_rescale_q(frame->best_effort_timestamp, stream->time_base,
                new AVRational { num = 1, den = state.OutputRate });
            long position = Math.Max(0, checked(timestamp - origin));
            if (!state.First && Math.Abs((decimal)position - state.Cursor) > state.OutputRate / 10)
            {
                FlushResampler(ref state, accept, cancellationToken);
                fixed (SwrContext** old = &state.Resampler) ffmpeg.swr_free(old);
                CreateResampler(ref state);
                state.Generation = checked(state.Generation + 1);
                state.Cursor = position;
            }
            else if (state.First) state.Cursor = position;
            state.TimelineAnchored = originKnown;
        }
        state.First = false;
        int capacity = ffmpeg.swr_get_out_samples(state.Resampler, frame->nb_samples);
        if (capacity < 0 || capacity > MaxOutputSamples) throw new InvalidDataException("重采样后的音频帧过大。");
        if (capacity == 0)
        {
            if (state.Strict) throw new InvalidDataException("重采样器无法确认音频帧，严格时间轴不可用。");
            return;
        }
        float[] samples = new float[checked(capacity * state.OutputChannels)];
        int converted;
        fixed (float* output = samples)
        {
            byte* outputBytes = (byte*)output;
            converted = ffmpeg.swr_convert(state.Resampler, &outputBytes, capacity, frame->extended_data, frame->nb_samples);
        }
        FfmpegVideoProbe.Check(converted, "重采样音频");
        Emit(samples, converted, ref state, accept, cancellationToken);
    }

    private static void CreateResampler(ref State state)
    {
        AVChannelLayout outputLayout = default;
        ffmpeg.av_channel_layout_default(&outputLayout, state.OutputChannels);
        try
        {
            fixed (SwrContext** resampler = &state.Resampler)
            fixed (AVChannelLayout* layout = &state.InputLayout)
                FfmpegVideoProbe.Check(ffmpeg.swr_alloc_set_opts2(resampler, &outputLayout, AVSampleFormat.AV_SAMPLE_FMT_FLT,
                    state.OutputRate, layout, state.InputFormat, state.InputRate, 0, null), "创建音频重采样器");
            FfmpegVideoProbe.Check(ffmpeg.swr_init(state.Resampler), "初始化音频重采样器");
        }
        finally { ffmpeg.av_channel_layout_uninit(&outputLayout); }
    }

    private static void FlushResampler(ref State state, Action<DecodedAudioBlock> accept, CancellationToken cancellationToken)
    {
        if (state.Resampler is null) return;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            float[] samples = new float[4096 * state.OutputChannels];
            int converted;
            fixed (float* output = samples)
            {
                byte* outputBytes = (byte*)output;
                converted = ffmpeg.swr_convert(state.Resampler, &outputBytes, 4096, null, 0);
            }
            FfmpegVideoProbe.Check(converted, "排空音频重采样器");
            if (converted == 0) return;
            Emit(samples, converted, ref state, accept, cancellationToken);
        }
    }

    private static void Emit(float[] samples, int count, ref State state, Action<DecodedAudioBlock> accept, CancellationToken cancellationToken)
    {
        if (count == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        int sampleCount = checked(count * state.OutputChannels);
        if (sampleCount != samples.Length) Array.Resize(ref samples, sampleCount);
        accept(new DecodedAudioBlock(state.Cursor, state.Generation, state.TimelineAnchored, samples));
        state.Cursor = checked(state.Cursor + count);
        state.Total = checked(state.Total + count);
    }
}
