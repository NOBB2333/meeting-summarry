using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>Encodes a small synthetic H.264 elementary stream; not the recording pipeline.</summary>
public static unsafe class FfmpegEncodeProbe
{
    public static void Encode(string outputPath)
    {
        FfmpegVideoProbe.Initialize();
        AVCodec* encoder = ffmpeg.avcodec_find_encoder_by_name("libx264");
        if (encoder is null) throw new InvalidOperationException("当前 FFmpeg 不包含 libx264 编码器。");
        AVCodecContext* context = null;
        AVFrame* frame = null;
        AVPacket* packet = null;
        AVDictionary* options = null;
        try
        {
            context = ffmpeg.avcodec_alloc_context3(encoder);
            if (context is null) throw new OutOfMemoryException();
            context->width = 320;
            context->height = 180;
            context->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            context->time_base = new AVRational { num = 1, den = 10 };
            context->framerate = new AVRational { num = 10, den = 1 };
            context->gop_size = 10;
            context->max_b_frames = 0;
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "preset", "veryfast", 0), "设置编码器");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "tune", "zerolatency", 0), "设置编码器");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(context, encoder, &options), "打开编码器");
            frame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (frame is null || packet is null) throw new OutOfMemoryException();
            frame->format = (int)context->pix_fmt;
            frame->width = context->width;
            frame->height = context->height;
            FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(frame, 32), "分配画面");
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            for (int index = 0; index < 15; index++)
            {
                FfmpegVideoProbe.Check(ffmpeg.av_frame_make_writable(frame), "准备画面");
                for (int y = 0; y < frame->height; y++)
                {
                    var row = new Span<byte>(frame->data[0] + y * frame->linesize[0], frame->width);
                    for (int x = 0; x < row.Length; x++) row[x] = (byte)((x + y + index * 3) % 220 + 16);
                }
                for (int plane = 1; plane < 3; plane++)
                    for (int y = 0; y < frame->height / 2; y++)
                        new Span<byte>(frame->data[(uint)plane] + y * frame->linesize[(uint)plane], frame->width / 2).Fill(128);
                frame->pts = index;
                FfmpegVideoProbe.Check(ffmpeg.avcodec_send_frame(context, frame), "提交画面");
                Drain(context, packet, output);
            }
            FfmpegVideoProbe.Check(ffmpeg.avcodec_send_frame(context, null), "结束编码");
            Drain(context, packet, output);
            output.Flush(true);
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static void Drain(AVCodecContext* context, AVPacket* packet, FileStream output)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_packet(context, packet);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "接收编码包");
            try { output.Write(new ReadOnlySpan<byte>(packet->data, packet->size)); }
            finally { ffmpeg.av_packet_unref(packet); }
        }
    }
}
