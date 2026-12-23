using System.Diagnostics;
using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Measurements from a video-only, offline reference encoding. Initialization and file hashing are excluded.</summary>
public sealed record ReferenceVideoEncodingResult(string FfmpegVersion, int Width, int Height, int MaximumFramesPerSecond,
    long DecodedFrames, long EncodedFrames, long EstimatedTimestamps, long EstimatedDurations,
    long DeclaredDurationMicroseconds, long NominalFrameDurationMicroseconds, long DurationMicroseconds,
    string EncoderName, bool HardwareEncoder, string? EncoderFallbackNotice, long ReportedMaxBitRate, int ReportedGopSize,
    double ElapsedSeconds, double ProcessCpuSeconds, long ManagedBytesAllocated,
    int Gen0Collections, int Gen1Collections, int Gen2Collections);

/// <summary>
/// Decodes a caller-owned reference stream, converts every frame to BGRA, applies the legacy
/// fixed-rate policy, and encodes selected frames using the normal recording writer.
/// This is not a screen, audio, live transcription, playback, or GPU benchmark.
/// </summary>
public static unsafe class FfmpegReferenceVideoEncoder
{
    private static readonly AVRational Microseconds = new() { num = 1, den = 1_000_000 };

    public static ReferenceVideoEncodingResult Encode(Stream source, Stream destination, int maximumFramesPerSecond,
        VideoEncodingOptions encoding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        if (encoding.Adaptive) throw new ArgumentException("参考视频基准要求关闭动态帧率。", nameof(encoding));
        if (maximumFramesPerSecond is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(maximumFramesPerSecond));
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* format = input.Format;
        AVCodec* decoder = null;
        int videoIndex = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &decoder, 0);
        FfmpegVideoProbe.Check(videoIndex, "查找参考视频流");
        if (decoder is null) throw new InvalidDataException("参考视频没有可用的解码器。");
        AVStream* stream = format->streams[videoIndex];
        if (stream->time_base.num <= 0 || stream->time_base.den <= 0)
            throw new InvalidDataException("参考视频时间基准无效。");
        AVCodecContext* codec = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        try
        {
            codec = ffmpeg.avcodec_alloc_context3(decoder);
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (codec is null || packet is null || frame is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(codec, stream->codecpar), "读取参考视频参数");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(codec, decoder, null), "打开参考视频解码器");
            int width = codec->width, height = codec->height;
            if (width is < 2 or > 8192 || height is < 2 or > 8192 || width % 2 != 0 || height % 2 != 0)
                throw new InvalidDataException("参考视频宽高必须是 2 至 8192 的偶数。");
            long nominalDuration = stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0
                ? checked(1_000_000L * stream->avg_frame_rate.den / stream->avg_frame_rate.num) : 33_333;
            if (nominalDuration <= 0) nominalDuration = 33_333;
            long declaredDuration = stream->duration > 0 && stream->duration != ffmpeg.AV_NOPTS_VALUE
                ? ffmpeg.av_rescale_q(stream->duration, stream->time_base, Microseconds) : 0;
            using var writer = new FfmpegFragmentedMp4Writer(destination, width, height, maximumFramesPerSecond,
                VideoEncoderPreference.Automatic, cancellationToken, encoding);
            using var consumer = new FrameConsumer(writer, width, height, stream->time_base, nominalDuration,
                maximumFramesPerSecond, cancellationToken);
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpuStart = process.TotalProcessorTime;
            long allocatedStart = GC.GetTotalAllocatedBytes();
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = ffmpeg.av_read_frame(format, packet);
                input.ThrowIfFailed();
                if (read == ffmpeg.AVERROR_EOF) break;
                input.Check(read, "读取参考视频包");
                try
                {
                    if (packet->stream_index != videoIndex) continue;
                    int sent = ffmpeg.avcodec_send_packet(codec, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        consumer.Drain(codec, frame);
                        sent = ffmpeg.avcodec_send_packet(codec, packet);
                    }
                    FfmpegVideoProbe.Check(sent, "提交参考视频包");
                    consumer.Drain(codec, frame);
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(codec, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                consumer.Drain(codec, frame);
                flush = ffmpeg.avcodec_send_packet(codec, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(flush, "结束参考视频解码");
            consumer.Drain(codec, frame);
            if (consumer.DecodedFrames == 0 || consumer.AcceptedFrames == 0)
                throw new InvalidDataException("参考视频没有可编码的画面。");
            long end = Math.Max(declaredDuration, consumer.LastEndMicroseconds);
            if (end <= consumer.LastAcceptedMicroseconds)
                throw new InvalidDataException("参考视频尾帧时长无效。");
            writer.Complete(end);
            elapsed.Stop();
            process.Refresh();
            return new ReferenceVideoEncodingResult(ffmpeg.av_version_info(), width, height, maximumFramesPerSecond,
                consumer.DecodedFrames, writer.EncodedFrames, consumer.EstimatedTimestamps, consumer.EstimatedDurations,
                declaredDuration, nominalDuration, end,
                writer.EncoderName, writer.UsesHardwareEncoder, writer.EncoderFallbackNotice, writer.EncoderMaxBitRate,
                writer.EncoderGopSize, elapsed.Elapsed.TotalSeconds, (process.TotalProcessorTime - cpuStart).TotalSeconds,
                GC.GetTotalAllocatedBytes() - allocatedStart, GC.CollectionCount(0) - gc0,
                GC.CollectionCount(1) - gc1, GC.CollectionCount(2) - gc2);
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&codec);
        }
    }

    private sealed class FrameConsumer : IDisposable
    {
        private readonly FfmpegFragmentedMp4Writer _writer;
        private readonly int _width, _height, _stride;
        private readonly AVRational _timeBase;
        private readonly long _nominalDuration, _interval;
        private readonly CancellationToken _cancellationToken;
        private readonly byte[] _bgra;
        private readonly byte*[] _sourcePlanes = new byte*[4], _targetPlanes = new byte*[4];
        private readonly int[] _sourceStrides = new int[4], _targetStrides = new int[4];
        private SwsContext* _scaler;
        private int _pixelFormat = -1;
        private long? _origin, _lastDecoded;

        public long DecodedFrames { get; private set; }
        public long AcceptedFrames { get; private set; }
        public long EstimatedTimestamps { get; private set; }
        public long EstimatedDurations { get; private set; }
        public long LastEndMicroseconds { get; private set; }
        public long LastAcceptedMicroseconds { get; private set; }

        public FrameConsumer(FfmpegFragmentedMp4Writer writer, int width, int height, AVRational timeBase,
            long nominalDuration, int fps, CancellationToken cancellationToken)
        {
            (_writer, _width, _height, _timeBase, _nominalDuration, _interval, _cancellationToken) =
                (writer, width, height, timeBase, nominalDuration, 1_000_000L / fps, cancellationToken);
            _stride = checked((width * 4 + 31) & ~31);
            _bgra = new byte[checked(_stride * height)];
        }

        public void Drain(AVCodecContext* codec, AVFrame* frame)
        {
            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int result = ffmpeg.avcodec_receive_frame(codec, frame);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
                FfmpegVideoProbe.Check(result, "解码参考视频画面");
                try { Consume(frame); }
                finally { ffmpeg.av_frame_unref(frame); }
            }
        }

        private void Consume(AVFrame* frame)
        {
            if (frame->width != _width || frame->height != _height || frame->format < 0)
                throw new InvalidDataException("参考视频在编码期间改变尺寸或像素格式不可用。");
            if (_scaler is null)
            {
                _pixelFormat = frame->format;
                _scaler = ffmpeg.sws_getContext(_width, _height, (AVPixelFormat)_pixelFormat, _width, _height,
                    AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BICUBIC, null, null, null);
                if (_scaler is null) throw new InvalidOperationException("无法转换参考视频像素格式。");
            }
            if (frame->format != _pixelFormat) throw new InvalidDataException("参考视频在编码期间改变像素格式。");
            long timestamp;
            if (frame->best_effort_timestamp == ffmpeg.AV_NOPTS_VALUE)
            {
                EstimatedTimestamps++;
                timestamp = checked((_origin ?? 0) + LastEndMicroseconds);
            }
            else timestamp = ffmpeg.av_rescale_q(frame->best_effort_timestamp, _timeBase, Microseconds);
            _origin ??= timestamp;
            long pts = Math.Max(0, checked(timestamp - _origin.Value));
            if (_lastDecoded is not null && pts < _lastDecoded.Value)
                throw new InvalidDataException("参考视频时间戳倒退，不能进行可比的固定帧率测试。");
            _lastDecoded = pts;
            long duration = frame->duration > 0 ? ffmpeg.av_rescale_q(frame->duration, _timeBase, Microseconds) : 0;
            if (duration <= 0) EstimatedDurations++;
            LastEndMicroseconds = checked(pts + (duration > 0 ? duration : _nominalDuration));
            for (int i = 0; i < 4; i++)
            {
                _sourcePlanes[i] = frame->data[(uint)i];
                _sourceStrides[i] = frame->linesize[(uint)i];
            }
            fixed (byte* target = _bgra)
            {
                _targetPlanes[0] = target;
                _targetStrides[0] = _stride;
                int rows = ffmpeg.sws_scale(_scaler, _sourcePlanes, _sourceStrides, 0, _height, _targetPlanes, _targetStrides);
                _targetPlanes[0] = null;
                if (rows != _height) throw new InvalidDataException("参考视频画面转换未完成。");
            }
            DecodedFrames++;
            if (AcceptedFrames == 0 || pts - LastAcceptedMicroseconds >= _interval)
            {
                _writer.AppendFrame(_bgra, _stride, pts);
                AcceptedFrames++;
                LastAcceptedMicroseconds = pts;
            }
        }

        public void Dispose()
        {
            if (_scaler is not null) { ffmpeg.sws_freeContext(_scaler); _scaler = null; }
        }
    }
}
