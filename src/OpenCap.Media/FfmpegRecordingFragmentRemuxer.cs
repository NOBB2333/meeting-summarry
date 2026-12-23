using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Copies decodable packets from an interrupted single-video MP4 into a new fragmented MP4.</summary>
public sealed unsafe class FfmpegRecordingFragmentRemuxer : IRecordingFragmentRemuxer
{
    public RecordingRemuxResult Remux(Stream source, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("恢复目标不可写入。", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* original = input.Format;
        string formatName = Marshal.PtrToStringUTF8((nint)original->iformat->name) ?? "";
        if (!formatName.Split(',').Contains("mp4", StringComparer.Ordinal) || original->nb_streams != 1)
            throw new InvalidDataException("只支持恢复单视频流的 OpenCap 无声 MP4 暂存文件。");
        AVStream* originalStream = original->streams[0];
        AVCodecParameters* parameters = originalStream->codecpar;
        if (parameters->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO
            || parameters->codec_id is not (AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_AV1)
            || parameters->width is < 2 or > 8192 || parameters->height is < 2 or > 8192
            || originalStream->time_base.num <= 0 || originalStream->time_base.den <= 0)
            throw new InvalidDataException("暂存文件的视频流格式或时间基准不受支持。");
        AVCodec* decoder = ffmpeg.avcodec_find_decoder(parameters->codec_id);
        if (decoder is null) throw new InvalidOperationException("当前 FFmpeg 不包含此视频格式的解码器。");
        AVFormatContext* output = null;
        AVCodecContext* decoding = null;
        AVFrame* frame = null;
        AVPacket* packet = null;
        AVDictionary* options = null;
        using var io = new FfmpegOutput(destination, cancellationToken);
        long written = 0;
        long decoded = 0;
        long previousDts = long.MinValue;
        bool damagedTail = false;
        try
        {
            decoding = ffmpeg.avcodec_alloc_context3(decoder);
            frame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (decoding is null || frame is null || packet is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(decoding, parameters), "读取视频参数");
            decoding->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoding, decoder, null), "打开恢复校验解码器");
            FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&output, null, "mp4", null!), "创建恢复文件");
            if (output is null) throw new OutOfMemoryException();
            AVStream* target = ffmpeg.avformat_new_stream(output, null);
            if (target is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(target->codecpar, parameters), "复制视频参数");
            target->codecpar->codec_tag = 0;
            target->time_base = originalStream->time_base;
            output->pb = io.Context;
            output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "movflags", "frag_keyframe+empty_moov+default_base_moof", 0), "设置恢复文件");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "frag_duration", "1000000", 0), "设置恢复分片");
            io.Check(ffmpeg.avformat_write_header(output, &options), "写入恢复文件头");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int result = ffmpeg.av_read_frame(original, packet);
                input.ThrowIfFailed();
                if (result == ffmpeg.AVERROR_EOF) break;
                if (result == ffmpeg.AVERROR_INVALIDDATA && written > 0) { damagedTail = true; break; }
                input.Check(result, "读取录制分片");
                try
                {
                    if (packet->stream_index != 0 || packet->pts == ffmpeg.AV_NOPTS_VALUE || packet->dts == ffmpeg.AV_NOPTS_VALUE
                        || packet->dts <= previousDts || packet->pts < packet->dts || packet->size <= 0
                        || (written == 0 && (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0))
                    {
                        if (written == 0) throw new InvalidDataException("暂存视频缺少有效的起始关键帧或时间戳。");
                        damagedTail = true;
                        break;
                    }
                    int sent = ffmpeg.avcodec_send_packet(decoding, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        if (!DrainDecoder(decoding, frame, ref decoded)) { damagedTail = true; break; }
                        sent = ffmpeg.avcodec_send_packet(decoding, packet);
                    }
                    if (sent == ffmpeg.AVERROR_INVALIDDATA && written > 0) { damagedTail = true; break; }
                    FfmpegVideoProbe.Check(sent, "校验录制画面");
                    if (!DrainDecoder(decoding, frame, ref decoded))
                    {
                        if (written == 0) throw new InvalidDataException("暂存视频没有可解码的起始画面。");
                        damagedTail = true;
                        break;
                    }
                    previousDts = packet->dts;
                    packet->stream_index = target->index;
                    ffmpeg.av_packet_rescale_ts(packet, originalStream->time_base, target->time_base);
                    io.Check(ffmpeg.av_write_frame(output, packet), "写入恢复的视频包");
                    written++;
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(decoding, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                if (!DrainDecoder(decoding, frame, ref decoded)) damagedTail = true;
                flush = ffmpeg.avcodec_send_packet(decoding, null);
            }
            if (flush != ffmpeg.AVERROR_EOF && flush != ffmpeg.AVERROR_INVALIDDATA)
                FfmpegVideoProbe.Check(flush, "结束画面校验");
            if (flush == ffmpeg.AVERROR_INVALIDDATA || !DrainDecoder(decoding, frame, ref decoded)) damagedTail = true;
            if (written == 0 || decoded == 0) throw new InvalidDataException("暂存文件没有可恢复的视频画面。");
            cancellationToken.ThrowIfCancellationRequested();
            io.Check(ffmpeg.av_write_trailer(output), "完成恢复文件");
            io.Flush();
            return new RecordingRemuxResult(written, damagedTail, decoded);
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
            if (output is not null) ffmpeg.avformat_free_context(output);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&decoding);
        }
    }

    private static bool DrainDecoder(AVCodecContext* decoding, AVFrame* frame, ref long decoded)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(decoding, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return true;
            if (result == ffmpeg.AVERROR_INVALIDDATA) return false;
            FfmpegVideoProbe.Check(result, "校验录制画面");
            decoded++;
            ffmpeg.av_frame_unref(frame);
        }
    }

}
