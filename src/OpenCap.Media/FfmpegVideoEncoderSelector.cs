using System.Diagnostics;
using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>
/// Probes the actual encoder and decoder at the requested geometry before opening the
/// recording output. Only successful software probes are cached; hardware can change.
/// </summary>
internal static unsafe class FfmpegVideoEncoderSelector
{
    private readonly record struct Candidate(string Name, bool Hardware, AVPixelFormat PixelFormat, AVCodecID CodecId);
    private readonly record struct SoftwareKey(string Name, int Width, int Height, int FramesPerSecond, VideoEncodingOptions Encoding);
    private static readonly object CacheGate = new();
    private static readonly Queue<SoftwareKey> SoftwareOrder = new();
    private static readonly HashSet<SoftwareKey> SoftwareSuccess = [];

    internal static AVCodecContext* Select(int width, int height, int fps, VideoEncoderPreference preference,
        CancellationToken cancellationToken, IReadOnlyList<string>? candidates, VideoEncodingOptions encoding, out string name, out bool hardware,
        out string? fallbackNotice)
    {
        if (!Enum.IsDefined(preference)) throw new ArgumentOutOfRangeException(nameof(preference));
        var failures = new List<string>();
        foreach (string candidateName in candidates ?? (encoding.EncoderName is { } explicitEncoder
            ? [explicitEncoder] : Defaults(preference, encoding)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Candidate candidate = Describe(candidateName);
            if (preference == VideoEncoderPreference.SoftwareOnly && candidate.Hardware
                || preference == VideoEncoderPreference.HardwareOnly && !candidate.Hardware
                || encoding.Codec != VideoCodecPreference.Automatic && candidate.CodecId != CodecId(encoding.Codec)) continue;
            AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name(candidate.Name);
            if (codec is null) { failures.Add(candidate.Name + "：当前 FFmpeg 未提供"); continue; }
            if (codec->id != candidate.CodecId) { failures.Add(candidate.Name + "：编码器类型不匹配"); continue; }
            var key = new SoftwareKey(candidate.Name, width, height, fps, encoding);
            try
            {
                if (candidate.Hardware || !SoftwareWasVerified(key))
                {
                    Probe(codec, candidate, width, height, fps, encoding, cancellationToken);
                    if (!candidate.Hardware) RememberSoftware(key);
                }
                cancellationToken.ThrowIfCancellationRequested();
                AVCodecContext* encoder = Open(codec, candidate, width, height, fps, encoding);
                name = candidate.Name;
                hardware = candidate.Hardware;
                fallbackNotice = failures.Count > 0 ? string.Join("；", failures) : null;
                return encoder;
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                if (!candidate.Hardware) ForgetSoftware(key);
                failures.Add(candidate.Name + "：" + error.Message);
            }
        }
        name = "";
        hardware = false;
        fallbackNotice = null;
        throw new InvalidOperationException("没有满足所选视频格式和编码方式的编码器。" + (failures.Count == 0 ? "" : " " + string.Join("；", failures)));
    }

    private static IReadOnlyList<string> Defaults(VideoEncoderPreference preference, VideoEncodingOptions encoding)
    {
        string[] Hardware(VideoCodecPreference codec) => OperatingSystem.IsMacOS() ? codec switch
        {
            VideoCodecPreference.H264 => ["h264_videotoolbox"], VideoCodecPreference.Hevc => ["hevc_videotoolbox"], _ => []
        } : OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? codec switch
        {
            VideoCodecPreference.H264 => ["h264_qsv", "h264_nvenc", "h264_amf"],
            VideoCodecPreference.Hevc => ["hevc_qsv", "hevc_nvenc", "hevc_amf"],
            VideoCodecPreference.Av1 => ["av1_qsv", "av1_nvenc", "av1_amf"], _ => []
        } : [];
        if (encoding.Codec == VideoCodecPreference.Automatic)
        {
            if (preference == VideoEncoderPreference.SoftwareOnly) return ["libx264"];
            if (OperatingSystem.IsMacOS())
                return preference == VideoEncoderPreference.HardwareOnly ? Hardware(VideoCodecPreference.H264)
                    : [.. Hardware(VideoCodecPreference.H264), "libx264"];
            string[] order = encoding.PreferH264
                ? [.. Hardware(VideoCodecPreference.H264), "libx264", .. Hardware(VideoCodecPreference.Hevc), .. Hardware(VideoCodecPreference.Av1)]
                : [.. Hardware(VideoCodecPreference.Av1), .. Hardware(VideoCodecPreference.Hevc), .. Hardware(VideoCodecPreference.H264), "libx264"];
            return preference == VideoEncoderPreference.HardwareOnly ? order.Where(name => name != "libx264").ToArray() : order;
        }
        string software = encoding.Codec switch
        {
            VideoCodecPreference.H264 => "libx264", VideoCodecPreference.Hevc => "libx265",
            VideoCodecPreference.Av1 => "libsvtav1", _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };
        if (preference == VideoEncoderPreference.SoftwareOnly) return [software];
        string[] hardware = Hardware(encoding.Codec);
        return preference == VideoEncoderPreference.HardwareOnly ? hardware : [.. hardware, software];
    }

    private static AVCodecID CodecId(VideoCodecPreference codec) => codec switch
    {
        VideoCodecPreference.H264 => AVCodecID.AV_CODEC_ID_H264,
        VideoCodecPreference.Hevc => AVCodecID.AV_CODEC_ID_HEVC,
        VideoCodecPreference.Av1 => AVCodecID.AV_CODEC_ID_AV1,
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    private static Candidate Describe(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("编码器名称无效。", nameof(name));
        bool hardware = name is not ("libx264" or "libx265" or "libsvtav1");
        AVCodecID codec = name.StartsWith("hevc_", StringComparison.Ordinal) || name == "libx265"
            ? AVCodecID.AV_CODEC_ID_HEVC : name.StartsWith("av1_", StringComparison.Ordinal) || name == "libsvtav1"
                ? AVCodecID.AV_CODEC_ID_AV1 : AVCodecID.AV_CODEC_ID_H264;
        AVPixelFormat format = name.EndsWith("_qsv", StringComparison.Ordinal) || name.EndsWith("_amf", StringComparison.Ordinal)
            ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P;
        return new Candidate(name, hardware, format, codec);
    }

    private static AVCodecContext* Open(AVCodec* codec, Candidate candidate, int width, int height, int fps, VideoEncodingOptions encoding)
    {
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        if (context is null) throw new OutOfMemoryException();
        AVDictionary* options = null;
        try
        {
            context->width = width;
            context->height = height;
            context->pix_fmt = candidate.PixelFormat;
            context->time_base = new AVRational { num = 1, den = 1_000_000 };
            context->framerate = new AVRational { num = fps, den = 1 };
            context->gop_size = checked(fps * (encoding.GopSeconds ?? 2));
            context->max_b_frames = 0;
            context->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            context->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            context->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            context->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            context->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            // The legacy low-load shortcut reduces workers for x264/x265 only;
            // do not silently change AV1 or hardware encoder threading.
            context->thread_count = encoding.FastSoftware && candidate.Name.StartsWith("libx26", StringComparison.Ordinal)
                ? Math.Clamp(Environment.ProcessorCount - 1, 1, 4) : Math.Clamp(Environment.ProcessorCount, 1, 8);
            if (!candidate.Hardware)
            {
                int quality = encoding.Quality ?? 23;
                if (candidate.Name == "libsvtav1")
                {
                    Set(&options, "preset", "8");
                    Set(&options, "crf", (quality + 5).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Set(&options, "svtav1-params", "lp=4:pred-struct=1");
                }
                else
                {
                    Set(&options, "preset", encoding.FastSoftware ? "ultrafast" : "veryfast");
                    Set(&options, "crf", quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (candidate.Name == "libx264")
                        Set(&options, "tune", encoding.Quality is null ? "zerolatency" : "stillimage,zerolatency");
                    else if (candidate.Name == "libx265")
                        Set(&options, "x265-params", encoding.FastSoftware
                            ? "log-level=error:pools=1:frame-threads=1:rc-lookahead=0:bframes=0"
                            : "log-level=error:pools=4:frame-threads=2:rc-lookahead=0:bframes=0");
                }
            }
            else
            {
                // Keep at least 4 Mbps for small or slow desktop captures and scale with
                // the actual geometry. Hardware quality must not be traded for low CPU.
                context->bit_rate = Math.Clamp((long)width * height * fps / 8, 4_000_000, 40_000_000);
                context->rc_max_rate = Math.Clamp(context->bit_rate * 2, 8_000_000, 80_000_000);
                context->rc_buffer_size = checked((int)Math.Min(int.MaxValue, context->rc_max_rate * 2));
                if (candidate.Name.EndsWith("_videotoolbox", StringComparison.Ordinal))
                { Set(&options, "realtime", "1"); Set(&options, "allow_sw", "0"); }
                else if (candidate.Name.EndsWith("_qsv", StringComparison.Ordinal))
                { Set(&options, "preset", "medium"); Set(&options, "async_depth", "1"); }
                else if (candidate.Name.EndsWith("_nvenc", StringComparison.Ordinal))
                { Set(&options, "preset", "p4"); Set(&options, "rc", "vbr"); Set(&options, "cq", (encoding.Quality ?? 23).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                else if (candidate.Name.EndsWith("_amf", StringComparison.Ordinal))
                { Set(&options, "quality", "balanced"); Set(&options, "rc", "vbr_peak"); }
            }
            // QSV's legacy ICQ mode follows quality but does not promise a VBV maximum.
            bool qsvQuality = candidate.Name.EndsWith("_qsv", StringComparison.Ordinal) && encoding.Quality is not null;
            if (qsvQuality)
            {
                context->global_quality = encoding.Quality!.Value;
                context->bit_rate = 0;
                context->rc_max_rate = 0;
                context->rc_buffer_size = 0;
            }
            else if (candidate.Name != "libsvtav1" && encoding.MaxBitRateKbps is int maximum)
            {
                long cap = checked((long)maximum * 1_000);
                context->rc_max_rate = cap;
                context->rc_buffer_size = checked(maximum * 2_000);
                if (candidate.Hardware)
                    context->bit_rate = candidate.Name.EndsWith("_amf", StringComparison.Ordinal) ? cap / 2 : cap * 3 / 4;
            }
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(context, codec, &options), "打开视频编码器");
            if (ffmpeg.av_dict_count(options) != 0) throw new InvalidDataException("编码器没有接受全部必要选项。");
            if (context->time_base.num != 1 || context->time_base.den != 1_000_000 || context->max_b_frames != 0)
                throw new InvalidDataException("编码器无法保持所需的时间基准或低延迟顺序。");
            AVCodecContext* result = context;
            context = null;
            return result;
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static void Set(AVDictionary** dictionary, string key, string value)
        => FfmpegVideoProbe.Check(ffmpeg.av_dict_set(dictionary, key, value, 0), "设置视频编码器");

    private static void Probe(AVCodec* codec, Candidate candidate, int width, int height, int fps, VideoEncodingOptions encoding, CancellationToken cancellationToken)
    {
        AVCodecContext* encoder = null;
        AVCodecContext* decoder = null;
        AVCodecParameters* parameters = null;
        AVFrame* input = null;
        AVFrame* output = null;
        AVPacket* packet = null;
        try
        {
            encoder = Open(codec, candidate, width, height, fps, encoding);
            AVCodec* decoderCodec = ffmpeg.avcodec_find_decoder(candidate.CodecId);
            if (decoderCodec is null) throw new InvalidOperationException("缺少所选格式的解码器，不能校验编码器。");
            decoder = ffmpeg.avcodec_alloc_context3(decoderCodec);
            parameters = ffmpeg.avcodec_parameters_alloc();
            input = ffmpeg.av_frame_alloc();
            output = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (decoder is null || parameters is null || input is null || output is null || packet is null)
                throw new OutOfMemoryException();
            decoder->thread_count = 1;
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_from_context(parameters, encoder), "读取测试编码参数");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(decoder, parameters), "配置测试解码器");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoder, decoderCodec, null), "打开测试解码器");
            input->format = (int)candidate.PixelFormat;
            input->width = width;
            input->height = height;
            input->color_primaries = encoder->color_primaries;
            input->color_trc = encoder->color_trc;
            input->colorspace = encoder->colorspace;
            input->color_range = encoder->color_range;
            FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(input, 32), "分配测试画面");
            long[] timestamps = candidate.Name == "libsvtav1" ? Enumerable.Range(0, 24).Select(index => index * 70_123L).ToArray()
                : candidate.Hardware || candidate.Name == "libx265" ? [0, 66_789, 133_456, 200_123, 266_891, 333_567]
                : [0, 66_789, 133_456];
            int received = 0;
            int decoded = 0;
            long previousDts = long.MinValue;
            for (int index = 0; index < timestamps.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Legacy hardware APIs can deliver a completed packet on the next
                // submission. Allow real device time instead of flooding a probe loop.
                if (candidate.Hardware && index > 0) Thread.Sleep(30);
                FfmpegVideoProbe.Check(ffmpeg.av_frame_make_writable(input), "准备测试画面");
                Fill(input, candidate.PixelFormat, width, height, checked((byte)ProbeLuma(index, timestamps.Length)));
                input->pts = timestamps[index];
                input->duration = index + 1 < timestamps.Length ? timestamps[index + 1] - timestamps[index] : 100_000;
                int sent = ffmpeg.avcodec_send_frame(encoder, input);
                if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    DrainPackets(encoder, decoder, packet, output, timestamps, ref received, ref previousDts, ref decoded);
                    sent = ffmpeg.avcodec_send_frame(encoder, input);
                }
                FfmpegVideoProbe.Check(sent, "提交测试画面");
                DrainPackets(encoder, decoder, packet, output, timestamps, ref received, ref previousDts, ref decoded);
            }
            // A hardware encoder may return EAGAIN while it completes frames in the
            // background. A candidate that only emits on final flush cannot preserve
            // ongoing recording fragments after an abrupt process exit.
            long pollStarted = Stopwatch.GetTimestamp();
            while (received == 0 && Stopwatch.GetElapsedTime(pollStarted) < TimeSpan.FromSeconds(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Thread.Sleep(10);
                DrainPackets(encoder, decoder, packet, output, timestamps, ref received, ref previousDts, ref decoded);
            }
            if (received == 0) throw new InvalidDataException("编码器在录制期间未及时输出可恢复画面。");
            int flush = ffmpeg.avcodec_send_frame(encoder, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                DrainPackets(encoder, decoder, packet, output, timestamps, ref received, ref previousDts, ref decoded);
                flush = ffmpeg.avcodec_send_frame(encoder, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(flush, "结束测试编码");
            DrainPackets(encoder, decoder, packet, output, timestamps, ref received, ref previousDts, ref decoded);
            int end = ffmpeg.avcodec_send_packet(decoder, null);
            if (end == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainFrames(decoder, output, timestamps, ref decoded); end = ffmpeg.avcodec_send_packet(decoder, null); }
            if (end != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(end, "结束测试解码");
            DrainFrames(decoder, output, timestamps, ref decoded);
            cancellationToken.ThrowIfCancellationRequested();
            if (received != timestamps.Length || decoded != timestamps.Length)
                throw new InvalidDataException("测试画面没有完整编码并解码。");
        }
        finally
        {
            ffmpeg.av_frame_free(&input);
            ffmpeg.av_frame_free(&output);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_parameters_free(&parameters);
            ffmpeg.avcodec_free_context(&decoder);
            ffmpeg.avcodec_free_context(&encoder);
        }
    }

    private static void Fill(AVFrame* frame, AVPixelFormat format, int width, int height, byte luma)
    {
        if (frame->data[0] is null || frame->data[1] is null || frame->linesize[0] < width)
            throw new InvalidDataException("测试画面的像素缓冲无效。");
        for (int y = 0; y < height; y++) new Span<byte>(frame->data[0] + y * frame->linesize[0], width).Fill(luma);
        if (format == AVPixelFormat.AV_PIX_FMT_NV12)
        {
            if (frame->linesize[1] < width) throw new InvalidDataException("测试画面的色度步长无效。");
            for (int y = 0; y < height / 2; y++) new Span<byte>(frame->data[1] + y * frame->linesize[1], width).Fill(128);
        }
        else
        {
            if (frame->data[2] is null || frame->linesize[1] < width / 2 || frame->linesize[2] < width / 2)
                throw new InvalidDataException("测试画面的色度缓冲无效。");
            for (int y = 0; y < height / 2; y++)
            {
                new Span<byte>(frame->data[1] + y * frame->linesize[1], width / 2).Fill(128);
                new Span<byte>(frame->data[2] + y * frame->linesize[2], width / 2).Fill(128);
            }
        }
    }

    private static void DrainPackets(AVCodecContext* encoder, AVCodecContext* decoder, AVPacket* packet, AVFrame* output,
        long[] timestamps, ref int received, ref long previousDts, ref int decoded)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_packet(encoder, packet);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "读取测试编码包");
            try
            {
                if (received >= timestamps.Length)
                    throw new InvalidDataException("测试编码包数量超出预期。");
                long expectedPts = timestamps[received];
                long rawPts = packet->pts;
                if (rawPts == ffmpeg.AV_NOPTS_VALUE || Math.Abs(rawPts - expectedPts) > 20
                    || packet->dts == ffmpeg.AV_NOPTS_VALUE || packet->size <= 0)
                    throw new InvalidDataException("测试编码包的时间戳或内容无效。");
                long dts = packet->dts <= rawPts && rawPts - packet->dts <= 20
                    ? expectedPts - (rawPts - packet->dts)
                    : packet->dts;
                if (dts <= previousDts || dts > expectedPts)
                    throw new InvalidDataException("测试编码包的时间戳或内容无效。");
                packet->pts = expectedPts;
                packet->dts = dts;
                previousDts = dts;
                received++;
                int sent = ffmpeg.avcodec_send_packet(decoder, packet);
                if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainFrames(decoder, output, timestamps, ref decoded); sent = ffmpeg.avcodec_send_packet(decoder, packet); }
                FfmpegVideoProbe.Check(sent, "提交测试解码包");
                DrainFrames(decoder, output, timestamps, ref decoded);
            }
            finally { ffmpeg.av_packet_unref(packet); }
        }
    }

    private static void DrainFrames(AVCodecContext* decoder, AVFrame* frame, long[] timestamps, ref int decoded)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(decoder, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "读取测试解码画面");
            try
            {
                int index = Array.IndexOf(timestamps, frame->pts);
                if (index < 0 || frame->decode_error_flags != 0 || frame->data[0] is null
                    || frame->width != decoder->width || frame->height != decoder->height || frame->linesize[0] < frame->width)
                    throw new InvalidDataException("测试画面解码失败或时间戳无效。");
                byte actual = frame->data[0][(frame->height / 2) * frame->linesize[0] + frame->width / 2];
                int expected = ProbeLuma(index, timestamps.Length);
                if (Math.Abs(actual - expected) > 16) throw new InvalidDataException("测试画面的亮度与输入不符。");
                decoded++;
            }
            finally { ffmpeg.av_frame_unref(frame); }
        }
    }

    private static int ProbeLuma(int index, int count) => count == 3 ? 32 + index * 48 : 32 + (index % 6) * 30;

    private static bool SoftwareWasVerified(SoftwareKey key) { lock (CacheGate) return SoftwareSuccess.Contains(key); }
    private static void RememberSoftware(SoftwareKey key)
    {
        lock (CacheGate)
        {
            if (!SoftwareSuccess.Add(key)) return;
            SoftwareOrder.Enqueue(key);
            while (SoftwareOrder.Count > 32) SoftwareSuccess.Remove(SoftwareOrder.Dequeue());
        }
    }
    private static void ForgetSoftware(SoftwareKey key) { lock (CacheGate) SoftwareSuccess.Remove(key); }
}
