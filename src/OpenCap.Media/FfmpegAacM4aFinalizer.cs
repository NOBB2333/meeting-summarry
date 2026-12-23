using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Losslessly remuxes a single fragmented AAC track into a seekable, finalized M4A.</summary>
public sealed unsafe class FfmpegAacM4aFinalizer : IAudioRecordingFinalizer
{
    public long Remux(Stream source, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite || !destination.CanSeek || destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("最终 M4A 必须写入一个空的、可定位的输出流。", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* original = input.Format;
        string formatName = Marshal.PtrToStringUTF8((nint)original->iformat->name) ?? "";
        if (!formatName.Split(',').Contains("mp4", StringComparer.Ordinal) || original->nb_streams != 1)
            throw new InvalidDataException("只支持单音轨的 AAC 暂存文件。");
        AVStream* originalStream = original->streams[0];
        AVCodecParameters* parameters = originalStream->codecpar;
        if (parameters->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO || parameters->codec_id != AVCodecID.AV_CODEC_ID_AAC
            || parameters->sample_rate != FfmpegFragmentedM4aWriter.SampleRate || parameters->ch_layout.nb_channels is not (1 or 2)
            || originalStream->time_base.num <= 0 || originalStream->time_base.den <= 0)
            throw new InvalidDataException("暂存音轨格式或时间基准不受支持。");
        AVFormatContext* output = null;
        AVPacket* packet = null;
        AVCodecContext* decoding = null;
        AVFrame* frame = null;
        using var io = new FfmpegOutput(destination, cancellationToken, seekable: true);
        try
        {
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_AAC);
            if (decoder is null) throw new InvalidOperationException("当前 FFmpeg 不包含 AAC 解码器。");
            decoding = ffmpeg.avcodec_alloc_context3(decoder);
            frame = ffmpeg.av_frame_alloc();
            if (decoding is null || frame is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(decoding, parameters), "读取 AAC 参数");
            decoding->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoding, decoder, null), "打开 AAC 校验解码器");
            FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&output, null, "ipod", null!), "创建最终 M4A");
            if (output is null) throw new OutOfMemoryException();
            AVStream* target = ffmpeg.avformat_new_stream(output, null);
            packet = ffmpeg.av_packet_alloc();
            if (target is null || packet is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(target->codecpar, parameters), "复制 AAC 参数");
            target->codecpar->codec_tag = 0;
            target->time_base = originalStream->time_base;
            output->pb = io.Context;
            output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            io.Check(ffmpeg.avformat_write_header(output, null), "写入最终 M4A 头");
            long count = 0;
            long decodedSamples = 0;
            long previousDts = long.MinValue;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int result = ffmpeg.av_read_frame(original, packet);
                input.ThrowIfFailed();
                if (result == ffmpeg.AVERROR_EOF) break;
                input.Check(result, "读取 AAC 暂存包");
                try
                {
                    if (packet->stream_index != 0 || packet->pts == ffmpeg.AV_NOPTS_VALUE || packet->dts == ffmpeg.AV_NOPTS_VALUE
                        || packet->dts <= previousDts || packet->pts < packet->dts || packet->size <= 0)
                        throw new InvalidDataException("AAC 暂存包的时间戳或内容无效。");
                    int sent = ffmpeg.avcodec_send_packet(decoding, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        DrainDecoder(decoding, frame, ref decodedSamples);
                        sent = ffmpeg.avcodec_send_packet(decoding, packet);
                    }
                    FfmpegVideoProbe.Check(sent, "校验 AAC 包");
                    DrainDecoder(decoding, frame, ref decodedSamples);
                    previousDts = packet->dts;
                    packet->stream_index = target->index;
                    ffmpeg.av_packet_rescale_ts(packet, originalStream->time_base, target->time_base);
                    io.Check(ffmpeg.av_write_frame(output, packet), "写入最终 AAC 包");
                    count++;
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(decoding, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                DrainDecoder(decoding, frame, ref decodedSamples);
                flush = ffmpeg.avcodec_send_packet(decoding, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(flush, "结束 AAC 校验");
            DrainDecoder(decoding, frame, ref decodedSamples);
            if (count == 0 || decodedSamples == 0) throw new InvalidDataException("AAC 暂存中没有可解码的音频。");
            cancellationToken.ThrowIfCancellationRequested();
            io.Check(ffmpeg.av_write_trailer(output), "完成最终 M4A");
            io.Flush();
            return count;
        }
        finally
        {
            if (output is not null) ffmpeg.avformat_free_context(output);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&decoding);
        }
    }

    private static void DrainDecoder(AVCodecContext* decoder, AVFrame* frame, ref long decodedSamples)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(decoder, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "校验 AAC 音频");
            decodedSamples = checked(decodedSamples + frame->nb_samples);
            ffmpeg.av_frame_unref(frame);
        }
    }
}
