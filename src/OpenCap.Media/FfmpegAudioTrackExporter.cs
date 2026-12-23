using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Meetings;

namespace OpenCap.Media;

public sealed record AudioTrackExportResult(int SourceStreamIndex, string Codec, long Packets, long VerifiedSamples);

/// <summary>Remuxes one selected audio stream into M4A without re-encoding it.</summary>
public static unsafe class FfmpegAudioTrackExporter
{
    public static AudioTrackExportResult Export(Stream source, Stream destination, int? streamIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (ReferenceEquals(source, destination)) throw new ArgumentException("音频导出源与目标不能是同一个流。", nameof(destination));
        if (!destination.CanRead || !destination.CanWrite || !destination.CanSeek || destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("音频导出目标必须是空的可读写、可定位流。", nameof(destination));
        if (streamIndex < 0) throw new ArgumentOutOfRangeException(nameof(streamIndex));
        cancellationToken.ThrowIfCancellationRequested();
        using var input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* original = input.Format;
        int selected = streamIndex ?? ffmpeg.av_find_best_stream(original, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
        input.ThrowIfFailed();
        if (selected < 0 || selected >= original->nb_streams || original->streams[selected]->index != selected
            || original->streams[selected]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO)
            throw new InvalidDataException("指定的容器流不存在或不是音频。");
        AVStream* audio = original->streams[selected];
        AVCodecParameters* parameters = audio->codecpar;
        if (audio->time_base.num <= 0 || audio->time_base.den <= 0 || parameters->sample_rate <= 0 || parameters->ch_layout.nb_channels <= 0)
            throw new InvalidDataException("音轨参数或时间基准无效。");
        string codecName = ffmpeg.avcodec_get_name(parameters->codec_id);
        long count = Remux(input, audio, destination, cancellationToken);

        // Independently reopen and decode the complete output, not just its header.
        destination.Position = 0;
        AudioStreamInspection inspection = FfmpegAudioStreamInspector.Inspect(destination, cancellationToken);
        if (inspection.Streams.Count != 1 || inspection.Streams[0].Codec != codecName)
            throw new InvalidDataException("导出文件的音轨或编码与来源不一致。");
        destination.Position = 0;
        DecodedAudioInfo decoded = FfmpegAudioDecoder.Decode(destination, inspection.Streams[0].Index,
            block => { try { cancellationToken.ThrowIfCancellationRequested(); } finally { Array.Clear(block.Samples); } }, cancellationToken);
        if (decoded.SampleCount <= 0) throw new InvalidDataException("导出文件没有可解码的音频。");
        return new AudioTrackExportResult(selected, codecName, count, decoded.SampleCount);
    }

    private static long Remux(FfmpegInput input, AVStream* audio, Stream destination, CancellationToken token)
    {
        AVFormatContext* output = null;
        AVPacket* packet = null;
        AVCodecContext* decoder = null;
        AVFrame* frame = null;
        using var io = new FfmpegOutput(destination, token, seekable: true);
        try
        {
            AVCodec* codec = ffmpeg.avcodec_find_decoder(audio->codecpar->codec_id);
            if (codec is null) throw new InvalidDataException("当前 FFmpeg 无法校验该音轨的编码。");
            decoder = ffmpeg.avcodec_alloc_context3(codec);
            frame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (decoder is null || frame is null || packet is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(decoder, audio->codecpar), "读取音轨编码参数");
            decoder->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoder, codec, null), "打开音频校验解码器");
            FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&output, null, "ipod", null!), "创建 M4A 输出");
            if (output is null) throw new OutOfMemoryException();
            AVStream* target = ffmpeg.avformat_new_stream(output, null);
            if (target is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(target->codecpar, audio->codecpar), "复制音轨参数");
            target->codecpar->codec_tag = 0;
            target->time_base = audio->time_base;
            output->pb = io.Context;
            output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            io.Check(ffmpeg.avformat_write_header(output, null), "写入 M4A 头；此音频编码可能不支持 M4A");
            long packets = 0, decodedFrames = 0, previousDts = long.MinValue;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = ffmpeg.av_read_frame(input.Format, packet);
                input.ThrowIfFailed();
                if (read == ffmpeg.AVERROR_EOF) break;
                input.Check(read, "读取媒体包");
                try
                {
                    if (packet->stream_index != audio->index) continue;
                    if (packet->pts == ffmpeg.AV_NOPTS_VALUE || packet->dts == ffmpeg.AV_NOPTS_VALUE
                        || packet->dts <= previousDts || packet->pts < packet->dts || packet->size <= 0)
                        throw new InvalidDataException("音轨包的时间戳或内容无效，无法安全导出。");
                    int sent = ffmpeg.avcodec_send_packet(decoder, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        Drain(decoder, frame, ref decodedFrames, token);
                        sent = ffmpeg.avcodec_send_packet(decoder, packet);
                    }
                    FfmpegVideoProbe.Check(sent, "校验原音频包");
                    Drain(decoder, frame, ref decodedFrames, token);
                    previousDts = packet->dts;
                    packet->stream_index = target->index;
                    packet->pos = -1;
                    ffmpeg.av_packet_rescale_ts(packet, audio->time_base, target->time_base);
                    io.Check(ffmpeg.av_write_frame(output, packet), "写入音频包");
                    packets = checked(packets + 1);
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(decoder, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                Drain(decoder, frame, ref decodedFrames, token);
                flush = ffmpeg.avcodec_send_packet(decoder, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(flush, "结束原音频校验");
            Drain(decoder, frame, ref decodedFrames, token);
            if (packets == 0 || decodedFrames == 0) throw new InvalidDataException("原媒体没有可解码的音频包。");
            token.ThrowIfCancellationRequested();
            io.Check(ffmpeg.av_write_trailer(output), "完成 M4A");
            io.Flush();
            return packets;
        }
        finally
        {
            if (output is not null) ffmpeg.avformat_free_context(output);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&decoder);
        }
    }

    private static void Drain(AVCodecContext* decoder, AVFrame* frame, ref long count, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int result = ffmpeg.avcodec_receive_frame(decoder, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "校验原音频帧");
            if (frame->decode_error_flags != 0) throw new InvalidDataException("原音频存在损坏的解码帧。");
            count = checked(count + 1);
            ffmpeg.av_frame_unref(frame);
        }
    }
}
