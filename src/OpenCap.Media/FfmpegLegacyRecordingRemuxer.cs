using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>
/// Restores a legacy H.264/HEVC/AV1 recording with AAC tracks to a new MP4. All tracks
/// must be supported and have decodable packets. The copy is verified before publication;
/// callers retain the original and must treat the tail as potentially incomplete.
/// </summary>
public sealed unsafe class FfmpegLegacyRecordingRemuxer : IRecordingFragmentRemuxer
{
    private const int MaximumTracks = 8;
    private const int MaximumPacketBytes = 64 * 1024 * 1024;
    private static readonly AVRational Microseconds = new() { num = 1, den = 1_000_000 };

    private sealed class Track : IDisposable
    {
        public nint Decoder;
        public AVMediaType Type;
        public AVCodecID Codec;
        public long Packets, Frames, PreviousDts = long.MinValue;
        public readonly IncrementalHash Payload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public readonly IncrementalHash Times = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public void Dispose()
        {
            if (Decoder != 0) { AVCodecContext* value = (AVCodecContext*)Decoder; ffmpeg.avcodec_free_context(&value); Decoder = 0; }
            Payload.Dispose();
            Times.Dispose();
        }
    }

    private sealed record AudioSignature(long Samples, int Discontinuities, bool Anchored, bool Complete, byte[] Hash);

    public RecordingRemuxResult Remux(Stream source, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanRead || !destination.CanWrite || !destination.CanSeek)
            throw new ArgumentException("恢复暂存流必须可读、可写和可定位。", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* original = input.Format;
        string formatName = Marshal.PtrToStringUTF8((nint)original->iformat->name) ?? "";
        int count = checked((int)original->nb_streams);
        if (!formatName.Split(',').Contains("mp4", StringComparer.Ordinal) || count is < 2 or > MaximumTracks)
            throw new InvalidDataException("旧版多轨恢复只支持包含画面和 AAC 音轨的 MP4。 ");
        var tracks = new List<Track>(count);
        AVFormatContext* output = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        bool damagedTail = false;
        try
        {
            int videos = 0, audios = 0;
            for (int index = 0; index < count; index++)
            {
                AVStream* stream = original->streams[index];
                AVCodecParameters* parameters = stream->codecpar;
                if (stream->index != index || stream->time_base.num <= 0 || stream->time_base.den <= 0)
                    throw new InvalidDataException("媒体轨道标识或时间基无效。 ");
                if (parameters->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    videos++;
                    if (parameters->codec_id is not (AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_AV1)
                        || parameters->width is < 2 or > 8192 || parameters->height is < 2 or > 8192)
                        throw new InvalidDataException("旧画面编码或尺寸不受支持；原文件保留。 ");
                }
                else if (parameters->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    audios++;
                    if (parameters->codec_id != AVCodecID.AV_CODEC_ID_AAC || parameters->sample_rate is < 8_000 or > 192_000
                        || parameters->ch_layout.nb_channels is < 1 or > 2)
                        throw new InvalidDataException("旧音轨不是支持的单声道或双声道 AAC；原文件保留。 ");
                }
                else throw new InvalidDataException("媒体包含不能安全保留的其他轨道，拒绝恢复。 ");
                AVCodec* decoder = ffmpeg.avcodec_find_decoder(parameters->codec_id);
                if (decoder is null) throw new InvalidDataException("缺少用于核验旧轨道的解码器。 ");
                var track = new Track { Type = parameters->codec_type, Codec = parameters->codec_id };
                tracks.Add(track);
                AVCodecContext* codec = ffmpeg.avcodec_alloc_context3(decoder);
                if (codec is null) throw new OutOfMemoryException();
                track.Decoder = (nint)codec;
                FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_to_context(codec, parameters), "读取旧轨道参数");
                codec->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;
                FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(codec, decoder, null), "打开旧轨道解码器");
            }
            if (videos != 1 || audios == 0) throw new InvalidDataException("旧版多轨恢复需要一条画面和至少一条 AAC 音轨。 ");
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null) throw new OutOfMemoryException();
            using (var io = new FfmpegOutput(destination, cancellationToken, seekable: true))
            {
                FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&output, null, "mp4", null!), "创建旧录制恢复文件");
                if (output is null) throw new OutOfMemoryException();
                FfmpegVideoProbe.Check(ffmpeg.av_dict_copy(&output->metadata, original->metadata, 0), "复制媒体信息");
                for (int index = 0; index < count; index++)
                {
                    AVStream* oldStream = original->streams[index];
                    AVStream* newStream = ffmpeg.avformat_new_stream(output, null);
                    if (newStream is null) throw new OutOfMemoryException();
                    FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_copy(newStream->codecpar, oldStream->codecpar), "复制旧轨道参数");
                    FfmpegVideoProbe.Check(ffmpeg.av_dict_copy(&newStream->metadata, oldStream->metadata, 0), "复制轨道信息");
                    newStream->codecpar->codec_tag = 0;
                    newStream->time_base = oldStream->time_base;
                    newStream->avg_frame_rate = oldStream->avg_frame_rate;
                    newStream->disposition = oldStream->disposition;
                }
                output->pb = io.Context;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
                io.Check(ffmpeg.avformat_write_header(output, null), "写入旧录制恢复文件头");
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = ffmpeg.av_read_frame(original, packet);
                    input.ThrowIfFailed();
                    if (read == ffmpeg.AVERROR_EOF) break;
                    if (read == ffmpeg.AVERROR_INVALIDDATA && tracks.All(track => track.Packets > 0)) { damagedTail = true; break; }
                    input.Check(read, "读取旧录制媒体包");
                    try
                    {
                        int index = packet->stream_index;
                        if (index < 0 || index >= count) throw new InvalidDataException("媒体包引用了未知轨道。 ");
                        Track track = tracks[index];
                        ValidatePacket(track, packet);
                        Decode(track, packet, frame);
                        RecordPacket(track, packet, original->streams[index]->time_base);
                        AVStream* target = output->streams[index];
                        ffmpeg.av_packet_rescale_ts(packet, original->streams[index]->time_base, target->time_base);
                        packet->stream_index = index;
                        packet->pos = -1;
                        io.Check(ffmpeg.av_interleaved_write_frame(output, packet), "写入旧录制媒体包");
                    }
                    finally { ffmpeg.av_packet_unref(packet); }
                }
                foreach (Track track in tracks)
                {
                    FlushDecoder(track, frame);
                    if (track.Packets == 0 || track.Frames == 0) throw new InvalidDataException("旧录制存在没有可解码内容的轨道。 ");
                }
                cancellationToken.ThrowIfCancellationRequested();
                io.Check(ffmpeg.av_write_trailer(output), "完成旧录制恢复文件");
                io.Flush();
                ffmpeg.avformat_free_context(output);
                output = null;
            }
            byte[][] payloads = tracks.Select(track => track.Payload.GetHashAndReset()).ToArray();
            byte[][] times = tracks.Select(track => track.Times.GetHashAndReset()).ToArray();
            VerifyCopy(source, destination, tracks, payloads, times, cancellationToken);
            return new RecordingRemuxResult(tracks.Where(track => track.Type == AVMediaType.AVMEDIA_TYPE_VIDEO).Sum(track => track.Packets), damagedTail);
        }
        finally
        {
            if (output is not null) ffmpeg.avformat_free_context(output);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            foreach (Track track in tracks) track.Dispose();
        }
    }

    private static void ValidatePacket(Track track, AVPacket* packet)
    {
        if (packet->pts == ffmpeg.AV_NOPTS_VALUE || packet->dts == ffmpeg.AV_NOPTS_VALUE
            || packet->dts <= track.PreviousDts || packet->size is <= 0 or > MaximumPacketBytes || packet->data is null
            || (track.Type == AVMediaType.AVMEDIA_TYPE_VIDEO && track.Packets == 0 && (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0))
            throw new InvalidDataException("旧录制包含无效的媒体包、时间戳或起始关键帧。 ");
        track.PreviousDts = packet->dts;
    }

    private static void RecordPacket(Track track, AVPacket* packet, AVRational timeBase)
    {
        Span<byte> metadata = stackalloc byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(metadata, packet->size);
        BinaryPrimitives.WriteInt64LittleEndian(metadata[4..], ffmpeg.av_rescale_q(packet->pts, timeBase, Microseconds));
        BinaryPrimitives.WriteInt64LittleEndian(metadata[12..], ffmpeg.av_rescale_q(packet->dts, timeBase, Microseconds));
        BinaryPrimitives.WriteInt64LittleEndian(metadata[20..], ffmpeg.av_rescale_q(packet->duration, timeBase, Microseconds));
        track.Payload.AppendData(metadata[..4]);
        track.Payload.AppendData(new ReadOnlySpan<byte>(packet->data, packet->size));
        track.Times.AppendData(metadata[4..]);
        track.Packets++;
    }

    private static void Decode(Track track, AVPacket* packet, AVFrame* frame)
    {
        AVCodecContext* codec = (AVCodecContext*)track.Decoder;
        int sent = ffmpeg.avcodec_send_packet(codec, packet);
        if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { Drain(track, frame); sent = ffmpeg.avcodec_send_packet(codec, packet); }
        FfmpegVideoProbe.Check(sent, "校验旧轨道媒体包");
        Drain(track, frame);
    }

    private static void FlushDecoder(Track track, AVFrame* frame)
    {
        AVCodecContext* codec = (AVCodecContext*)track.Decoder;
        int sent = ffmpeg.avcodec_send_packet(codec, null);
        if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { Drain(track, frame); sent = ffmpeg.avcodec_send_packet(codec, null); }
        if (sent != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(sent, "结束旧轨道校验");
        Drain(track, frame);
    }

    private static void Drain(Track track, AVFrame* frame)
    {
        while (true)
        {
            int value = ffmpeg.avcodec_receive_frame((AVCodecContext*)track.Decoder, frame);
            if (value == ffmpeg.AVERROR(ffmpeg.EAGAIN) || value == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(value, "解码旧轨道");
            try
            {
                if (frame->decode_error_flags != 0) throw new InvalidDataException("旧媒体包解码不完整。 ");
                track.Frames++;
            }
            finally { ffmpeg.av_frame_unref(frame); }
        }
    }

    private static void VerifyCopy(Stream source, Stream destination, List<Track> originalTracks, byte[][] payloads, byte[][] times,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using FfmpegInput copy = FfmpegInput.Open(destination, cancellationToken);
        AVFormatContext* format = copy.Format;
        if (format->nb_streams != originalTracks.Count) throw new InvalidDataException("恢复副本的轨道数量发生变化。 ");
        var verified = new List<Track>(originalTracks.Count);
        AVPacket* packet = ffmpeg.av_packet_alloc();
        if (packet is null) throw new OutOfMemoryException();
        try
        {
            for (int index = 0; index < originalTracks.Count; index++)
            {
                AVStream* stream = format->streams[index];
                Track old = originalTracks[index];
                if (stream->index != index || stream->codecpar->codec_type != old.Type || stream->codecpar->codec_id != old.Codec
                    || stream->time_base.num <= 0 || stream->time_base.den <= 0)
                    throw new InvalidDataException("恢复副本的轨道参数发生变化。 ");
                verified.Add(new Track { Type = old.Type, Codec = old.Codec });
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = ffmpeg.av_read_frame(format, packet);
                copy.ThrowIfFailed();
                if (read == ffmpeg.AVERROR_EOF) break;
                copy.Check(read, "核验恢复副本");
                try
                {
                    int index = packet->stream_index;
                    if (index < 0 || index >= verified.Count) throw new InvalidDataException("恢复副本包含未知轨道。 ");
                    Track track = verified[index];
                    ValidatePacket(track, packet);
                    RecordPacket(track, packet, format->streams[index]->time_base);
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            for (int index = 0; index < verified.Count; index++)
            {
                Track track = verified[index];
                if (track.Packets != originalTracks[index].Packets
                    || !CryptographicOperations.FixedTimeEquals(payloads[index], track.Payload.GetHashAndReset())
                    || !CryptographicOperations.FixedTimeEquals(times[index], track.Times.GetHashAndReset()))
                    throw new InvalidDataException("恢复副本的媒体包或时间戳与源文件不一致，未发布。 ");
                if (track.Type != AVMediaType.AVMEDIA_TYPE_AUDIO) continue;
                AudioSignature before = AudioDigest(source, index, cancellationToken);
                AudioSignature after = AudioDigest(destination, index, cancellationToken);
                if (before.Samples != after.Samples || before.Discontinuities != after.Discontinuities
                    || before.Anchored != after.Anchored || before.Complete != after.Complete
                    || !CryptographicOperations.FixedTimeEquals(before.Hash, after.Hash))
                    throw new InvalidDataException("恢复副本的音频采样或时间映射与源文件不一致，未发布。 ");
            }
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            foreach (Track track in verified) track.Dispose();
        }
    }

    private static AudioSignature AudioDigest(Stream stream, int index, CancellationToken token)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        DecodedAudioInfo info = FfmpegAudioDecoder.DecodeStrict(stream, index, block =>
        {
            Span<byte> timing = stackalloc byte[13];
            BinaryPrimitives.WriteInt64LittleEndian(timing, block.StartSample);
            BinaryPrimitives.WriteInt32LittleEndian(timing[8..], block.Generation);
            timing[12] = block.TimelineAnchored ? (byte)1 : (byte)0;
            hash.AppendData(timing);
            hash.AppendData(MemoryMarshal.AsBytes(block.Samples.AsSpan()));
        }, token);
        return new AudioSignature(info.SampleCount, info.Discontinuities, info.ContainerOriginKnown, info.TimestampsComplete, hash.GetHashAndReset());
    }
}
