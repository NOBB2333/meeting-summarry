using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

public sealed record BgraProbeFrame(int Width, int Height, int Stride, byte[] Pixels);
public sealed record BgraRoundTripResult(int SubmittedFrames, int EncodedPackets, int DecodedFrames, long EncodedBytes);

/// <summary>In-memory BGRA-to-H.264 round trip; not a recording session or container writer.</summary>
public static unsafe class FfmpegBgraRoundTripProbe
{
    public static BgraRoundTripResult Run(IReadOnlyList<BgraProbeFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count is < 1 or > 30) throw new ArgumentException("探针需要 1 至 30 帧。", nameof(frames));
        int width = frames[0].Width;
        int height = frames[0].Height;
        if (width is < 2 or > 4096 || height is < 2 or > 4096 || width % 2 != 0 || height % 2 != 0)
            throw new ArgumentException("画面尺寸必须是 2 至 4096 的偶数。", nameof(frames));
        foreach (BgraProbeFrame frame in frames)
            if (frame.Width != width || frame.Height != height || frame.Stride < checked(width * 4)
                || frame.Pixels is null || frame.Pixels.LongLength < (long)frame.Stride * height)
                throw new ArgumentException("BGRA 画面尺寸或步长无效。", nameof(frames));

        FfmpegVideoProbe.Initialize();
        if (ffmpeg.swscale_version() >> 16 != 10)
            throw new InvalidOperationException("FFmpeg swscale 原生库 ABI 与 9.x 绑定不一致。");
        AVCodec* encoder = ffmpeg.avcodec_find_encoder_by_name("libx264");
        AVCodec* decoder = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (encoder is null || decoder is null) throw new InvalidOperationException("当前 FFmpeg 不包含 H.264 编码器或解码器。");
        AVCodecContext* encoding = null;
        AVCodecContext* decoding = null;
        AVFrame* input = null;
        AVFrame* output = null;
        AVPacket* packet = null;
        AVDictionary* options = null;
        SwsContext* conversion = null;
        try
        {
            encoding = ffmpeg.avcodec_alloc_context3(encoder);
            decoding = ffmpeg.avcodec_alloc_context3(decoder);
            input = ffmpeg.av_frame_alloc();
            output = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (encoding is null || decoding is null || input is null || output is null || packet is null)
                throw new OutOfMemoryException();
            encoding->width = width;
            encoding->height = height;
            encoding->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            encoding->time_base = new AVRational { num = 1, den = 10 };
            encoding->framerate = new AVRational { num = 10, den = 1 };
            encoding->gop_size = 10;
            encoding->max_b_frames = 0;
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "preset", "veryfast", 0), "设置编码器");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "tune", "zerolatency", 0), "设置编码器");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(encoding, encoder, &options), "打开编码器");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoding, decoder, null), "打开解码器");
            input->format = (int)encoding->pix_fmt;
            input->width = width;
            input->height = height;
            FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(input, 32), "分配画面");
            conversion = ffmpeg.sws_getContext(width, height, AVPixelFormat.AV_PIX_FMT_BGRA, width, height,
                AVPixelFormat.AV_PIX_FMT_YUV420P, (int)SwsFlags.SWS_BILINEAR, null, null, null);
            if (conversion is null) throw new InvalidOperationException("无法创建画面转换器。");
            int encodedPackets = 0;
            int decodedFrames = 0;
            long encodedBytes = 0;
            for (int index = 0; index < frames.Count; index++)
            {
                BgraProbeFrame frame = frames[index];
                FfmpegVideoProbe.Check(ffmpeg.av_frame_make_writable(input), "准备画面");
                fixed (byte* source = frame.Pixels)
                {
                    byte*[] sourcePlanes = [source, null, null, null];
                    int[] sourceStrides = [frame.Stride, 0, 0, 0];
                    byte*[] targetPlanes = [input->data[0], input->data[1], input->data[2], input->data[3]];
                    int[] targetStrides = [input->linesize[0], input->linesize[1], input->linesize[2], input->linesize[3]];
                    int rows = ffmpeg.sws_scale(conversion, sourcePlanes, sourceStrides, 0, height, targetPlanes, targetStrides);
                    if (rows != height) throw new InvalidDataException("BGRA 画面转换未完成。");
                }
                input->pts = index;
                FfmpegVideoProbe.Check(ffmpeg.avcodec_send_frame(encoding, input), "提交画面");
                DrainEncoder(encoding, decoding, packet, output, ref encodedPackets, ref decodedFrames, ref encodedBytes);
            }
            FfmpegVideoProbe.Check(ffmpeg.avcodec_send_frame(encoding, null), "结束编码");
            DrainEncoder(encoding, decoding, packet, output, ref encodedPackets, ref decodedFrames, ref encodedBytes);
            int flush = ffmpeg.avcodec_send_packet(decoding, null);
            if (flush != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(flush, "结束解码");
            DrainDecoder(decoding, output, ref decodedFrames);
            return new BgraRoundTripResult(frames.Count, encodedPackets, decodedFrames, encodedBytes);
        }
        finally
        {
            ffmpeg.sws_freeContext(conversion);
            ffmpeg.av_dict_free(&options);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&output);
            ffmpeg.av_frame_free(&input);
            ffmpeg.avcodec_free_context(&decoding);
            ffmpeg.avcodec_free_context(&encoding);
        }
    }

    private static void DrainEncoder(AVCodecContext* encoding, AVCodecContext* decoding, AVPacket* packet, AVFrame* output,
        ref int encodedPackets, ref int decodedFrames, ref long encodedBytes)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_packet(encoding, packet);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "接收编码包");
            try
            {
                encodedPackets++;
                encodedBytes += packet->size;
                int sent = ffmpeg.avcodec_send_packet(decoding, packet);
                if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    DrainDecoder(decoding, output, ref decodedFrames);
                    sent = ffmpeg.avcodec_send_packet(decoding, packet);
                }
                FfmpegVideoProbe.Check(sent, "提交编码包");
                DrainDecoder(decoding, output, ref decodedFrames);
            }
            finally { ffmpeg.av_packet_unref(packet); }
        }
    }

    private static void DrainDecoder(AVCodecContext* decoding, AVFrame* output, ref int decodedFrames)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(decoding, output);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "接收视频帧");
            decodedFrames++;
            ffmpeg.av_frame_unref(output);
        }
    }
}
