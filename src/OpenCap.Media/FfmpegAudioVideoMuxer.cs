using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

public sealed record AudioVideoMuxResult(long VideoPackets, long AudioPackets, long AudioOffsetMilliseconds);

/// <summary>Losslessly combines one supported video and one AAC audio stream with an explicit relative offset.</summary>
public static unsafe class FfmpegAudioVideoMuxer
{
    public static AudioVideoMuxResult Mux(Stream video, Stream audio, Stream destination, long audioOffsetMilliseconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanRead || !destination.CanWrite || !destination.CanSeek || destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("合成目标必须是空的可读写、可定位输出流。", nameof(destination));
        if (audioOffsetMilliseconds is < -86_400_000 or > 86_400_000) throw new ArgumentOutOfRangeException(nameof(audioOffsetMilliseconds));
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput videoInput = FfmpegInput.Open(video, cancellationToken);
        using FfmpegInput audioInput = FfmpegInput.Open(audio, cancellationToken);
        AVStream* videoSource = Validate(videoInput.Format, AVMediaType.AVMEDIA_TYPE_VIDEO, null);
        AVStream* audioSource = Validate(audioInput.Format, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC);
        if (videoSource->codecpar->width is < 2 or > 8192 || videoSource->codecpar->height is < 2 or > 8192
            || audioSource->codecpar->sample_rate <= 0 || audioSource->codecpar->ch_layout.nb_channels is < 1 or > 2)
            throw new InvalidDataException("音视频流格式不受支持。");
        long videoShift = Shift(videoSource, Math.Max(0, -audioOffsetMilliseconds));
        long audioShift = Shift(audioSource, Math.Max(0, audioOffsetMilliseconds));
        AVFormatContext* output = null;
        AVPacket* videoPacket = null;
        AVPacket* audioPacket = null;
        AVCodecContext* videoDecoder = null;
        AVCodecContext* audioDecoder = null;
        AVFrame* frame = null;
        using var io = new FfmpegOutput(destination, cancellationToken, seekable: true);
        try
        {
            videoDecoder = OpenDecoder(videoSource->codecpar);
            audioDecoder = OpenDecoder(audioSource->codecpar);
            frame = ffmpeg.av_frame_alloc();
            videoPacket = ffmpeg.av_packet_alloc();
            audioPacket = ffmpeg.av_packet_alloc();
            if (frame is null || videoPacket is null || audioPacket is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&output, null, "mp4", null!), "创建合成文件");
            if (output is null) throw new OutOfMemoryException();
            AVStream* videoTarget = ffmpeg.avformat_new_stream(output, null);
            AVStream* audioTarget = ffmpeg.avformat_new_stream(output, null);
            if (videoTarget is null || audioTarget is null) throw new OutOfMemoryException();
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(videoTarget->codecpar, videoSource->codecpar), "复制视频参数");
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(audioTarget->codecpar, audioSource->codecpar), "复制音频参数");
            videoTarget->codecpar->codec_tag = 0;
            audioTarget->codecpar->codec_tag = 0;
            videoTarget->time_base = videoSource->time_base;
            audioTarget->time_base = audioSource->time_base;
            output->pb = io.Context;
            output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            io.Check(ffmpeg.avformat_write_header(output, null), "写入合成文件头");
            bool hasVideo = false, hasAudio = false, videoEof = false, audioEof = false;
            long videoCount = 0, audioCount = 0, videoDecoded = 0, audioDecoded = 0;
            long previousVideoDts = long.MinValue, previousAudioDts = long.MinValue;
            uint initialAudioSkip = 0;
            bool inspectedFirstAudioPacket = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!hasVideo && !videoEof)
                    hasVideo = ReadPacket(videoInput, videoPacket, videoSource, videoDecoder, frame, videoShift,
                        ref previousVideoDts, ref videoDecoded, ref videoEof);
                if (!hasAudio && !audioEof)
                {
                    hasAudio = ReadPacket(audioInput, audioPacket, audioSource, audioDecoder, frame, audioShift,
                        ref previousAudioDts, ref audioDecoded, ref audioEof);
                    if (hasAudio && !inspectedFirstAudioPacket)
                    {
                        inspectedFirstAudioPacket = true;
                        ulong size = 0;
                        byte* sideData = ffmpeg.av_packet_get_side_data(audioPacket, AVPacketSideDataType.AV_PKT_DATA_SKIP_SAMPLES, &size);
                        if (sideData is not null)
                        {
                            if (size < 10) throw new InvalidDataException("AAC 预留采样信息无效。");
                            initialAudioSkip = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(sideData, 4));
                        }
                        long firstPts = checked(audioPacket->pts - audioShift);
                        if (audioOffsetMilliseconds > 0 && initialAudioSkip == 0 && firstPts < audioSource->start_time)
                            throw new InvalidDataException("AAC 开头存在无法核验的预留采样，无法安全合成。");
                        if (initialAudioSkip > 0)
                        {
                            long leadingSamples = ffmpeg.av_rescale_q(checked(audioSource->start_time - firstPts), audioSource->time_base,
                                new AVRational { num = 1, den = audioSource->codecpar->sample_rate });
                            if (initialAudioSkip > audioSource->codecpar->sample_rate * 2L || Math.Abs(leadingSamples - initialAudioSkip) > 1)
                                throw new InvalidDataException("AAC 的预留采样与时间戳不一致，无法安全合成。");
                        }
                    }
                }
                if (!hasVideo && !hasAudio) break;
                bool takeVideo = hasVideo && (!hasAudio || ffmpeg.av_compare_ts(videoPacket->dts, videoSource->time_base,
                    audioPacket->dts, audioSource->time_base) <= 0);
                AVPacket* packet = takeVideo ? videoPacket : audioPacket;
                AVStream* source = takeVideo ? videoSource : audioSource;
                AVStream* target = takeVideo ? videoTarget : audioTarget;
                packet->stream_index = target->index;
                ffmpeg.av_packet_rescale_ts(packet, source->time_base, target->time_base);
                io.Check(ffmpeg.av_write_frame(output, packet), "写入合成媒体包");
                ffmpeg.av_packet_unref(packet);
                if (takeVideo) { hasVideo = false; videoCount++; } else { hasAudio = false; audioCount++; }
            }
            FlushDecoder(videoDecoder, frame, ref videoDecoded);
            FlushDecoder(audioDecoder, frame, ref audioDecoded);
            if (videoCount == 0 || audioCount == 0 || videoDecoded == 0 || audioDecoded == 0)
                throw new InvalidDataException("媒体中没有可解码的音频或视频。");
            cancellationToken.ThrowIfCancellationRequested();
            io.Check(ffmpeg.av_write_trailer(output), "完成合成文件");
            io.Flush();
            if (audioOffsetMilliseconds > 0 && initialAudioSkip > 0)
            {
                long offsetTicks = ffmpeg.av_rescale_q(audioOffsetMilliseconds, new AVRational { num = 1, den = 1000 }, audioSource->time_base);
                Mp4AudioPrimingEditor.Apply(destination, offsetTicks, audioSource->time_base.num, audioSource->time_base.den,
                    initialAudioSkip, audioSource->codecpar->sample_rate);
            }
            return new AudioVideoMuxResult(videoCount, audioCount, audioOffsetMilliseconds);
        }
        finally
        {
            if (output is not null) ffmpeg.avformat_free_context(output);
            ffmpeg.av_packet_free(&videoPacket);
            ffmpeg.av_packet_free(&audioPacket);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&videoDecoder);
            ffmpeg.avcodec_free_context(&audioDecoder);
        }
    }

    private static AVStream* Validate(AVFormatContext* format, AVMediaType mediaType, AVCodecID? codec)
    {
        string name = Marshal.PtrToStringUTF8((nint)format->iformat->name) ?? "";
        if (!name.Split(',').Contains("mp4", StringComparer.Ordinal) || format->nb_streams != 1)
            throw new InvalidDataException("请选择仅有一条媒体流的 MP4 画面和 M4A 音频。");
        AVStream* stream = format->streams[0];
        if (stream->codecpar->codec_type != mediaType || (codec is not null && stream->codecpar->codec_id != codec)
            || (mediaType == AVMediaType.AVMEDIA_TYPE_VIDEO && stream->codecpar->codec_id is not
                (AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_AV1))
            || stream->time_base.num <= 0 || stream->time_base.den <= 0 || stream->start_time == ffmpeg.AV_NOPTS_VALUE)
            throw new InvalidDataException("媒体编码或起始时间不受支持。");
        return stream;
    }

    private static long Shift(AVStream* stream, long milliseconds)
    {
        long offset = ffmpeg.av_rescale_q(milliseconds, new AVRational { num = 1, den = 1000 }, stream->time_base);
        return checked(offset - stream->start_time);
    }

    private static AVCodecContext* OpenDecoder(AVCodecParameters* parameters)
    {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(parameters->codec_id);
        if (codec is null) throw new InvalidOperationException("当前 FFmpeg 缺少媒体校验解码器。");
        AVCodecContext* decoder = ffmpeg.avcodec_alloc_context3(codec);
        if (decoder is null) throw new OutOfMemoryException();
        try
        {
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(decoder, parameters), "读取媒体编码参数");
            decoder->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;
            FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(decoder, codec, null), "打开媒体校验解码器");
            return decoder;
        }
        catch { ffmpeg.avcodec_free_context(&decoder); throw; }
    }

    private static bool ReadPacket(FfmpegInput input, AVPacket* packet, AVStream* stream, AVCodecContext* decoder,
        AVFrame* frame, long shift, ref long previousDts, ref long decoded, ref bool eof)
    {
        int read = ffmpeg.av_read_frame(input.Format, packet);
        input.ThrowIfFailed();
        if (read == ffmpeg.AVERROR_EOF) { eof = true; return false; }
        input.Check(read, "读取合成媒体包");
        if (packet->stream_index != stream->index || packet->pts == ffmpeg.AV_NOPTS_VALUE || packet->dts == ffmpeg.AV_NOPTS_VALUE
            || packet->dts <= previousDts || packet->size <= 0)
            throw new InvalidDataException("媒体包时间戳或内容无效。");
        int sent = ffmpeg.avcodec_send_packet(decoder, packet);
        if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            DrainDecoder(decoder, frame, ref decoded);
            sent = ffmpeg.avcodec_send_packet(decoder, packet);
        }
        FfmpegVideoProbe.Check(sent, "校验媒体包");
        DrainDecoder(decoder, frame, ref decoded);
        previousDts = packet->dts;
        packet->pts = checked(packet->pts + shift);
        packet->dts = checked(packet->dts + shift);
        return true;
    }

    private static void FlushDecoder(AVCodecContext* decoder, AVFrame* frame, ref long decoded)
    {
        int sent = ffmpeg.avcodec_send_packet(decoder, null);
        if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            DrainDecoder(decoder, frame, ref decoded);
            sent = ffmpeg.avcodec_send_packet(decoder, null);
        }
        if (sent != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(sent, "结束媒体校验");
        DrainDecoder(decoder, frame, ref decoded);
    }

    private static void DrainDecoder(AVCodecContext* decoder, AVFrame* frame, ref long decoded)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(decoder, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "校验媒体内容");
            if (frame->decode_error_flags != 0) throw new InvalidDataException("媒体存在损坏的解码帧。");
            decoded = checked(decoded + 1);
            ffmpeg.av_frame_unref(frame);
        }
    }
}
