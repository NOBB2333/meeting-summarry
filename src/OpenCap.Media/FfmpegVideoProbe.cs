using System.Runtime.InteropServices;
using DevEnvy.FFmpeg.Binaries;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace OpenCap.Media;

public sealed record VideoProbeResult(string Version, int Width, int Height, long DecodedFrames, int? FirstFrameMeanLuma = null);

/// <summary>Local-file decoder used to prove the pinned FFmpeg 9 ABI. Not the playback service.</summary>
public static unsafe class FfmpegVideoProbe
{
    private static readonly object InitializationLock = new();
    private static bool initialized;

    public static VideoProbeResult Decode(string path, Action<long, int>? frameLuma = null)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("媒体文件不存在", fullPath);
        Initialize();
        AVFormatContext* format = null;
        AVCodecContext* codec = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        AVDictionary* options = null;
        try
        {
            Check(ffmpeg.av_dict_set(&options, "protocol_whitelist", "file", 0), "限制输入协议");
            Check(ffmpeg.avformat_open_input(&format, fullPath, null, &options), "打开媒体");
            Check(ffmpeg.avformat_find_stream_info(format, null), "读取媒体流");
            AVCodec* decoder = null;
            int videoIndex = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &decoder, 0);
            Check(videoIndex, "查找视频流");
            if (decoder is null) throw new InvalidDataException("没有可用的视频解码器。");
            codec = ffmpeg.avcodec_alloc_context3(decoder);
            if (codec is null) throw new OutOfMemoryException();
            Check(ffmpeg.avcodec_parameters_to_context(codec, format->streams[videoIndex]->codecpar), "读取编码参数");
            Check(ffmpeg.avcodec_open2(codec, decoder, null), "打开解码器");
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null) throw new OutOfMemoryException();
            long count = 0;
            int? firstFrameMeanLuma = null;
            while (true)
            {
                int read = ffmpeg.av_read_frame(format, packet);
                if (read == ffmpeg.AVERROR_EOF) break;
                Check(read, "读取媒体包");
                try
                {
                    if (packet->stream_index != videoIndex) continue;
                    int sent = ffmpeg.avcodec_send_packet(codec, packet);
                    if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        Drain(codec, frame, ref count, ref firstFrameMeanLuma, frameLuma);
                        sent = ffmpeg.avcodec_send_packet(codec, packet);
                    }
                    Check(sent, "提交视频包");
                    Drain(codec, frame, ref count, ref firstFrameMeanLuma, frameLuma);
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
            int flush = ffmpeg.avcodec_send_packet(codec, null);
            if (flush == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                Drain(codec, frame, ref count, ref firstFrameMeanLuma, frameLuma);
                flush = ffmpeg.avcodec_send_packet(codec, null);
            }
            if (flush != ffmpeg.AVERROR_EOF) Check(flush, "结束视频解码");
            Drain(codec, frame, ref count, ref firstFrameMeanLuma, frameLuma);
            if (count == 0) throw new InvalidDataException("视频流没有解码出任何画面。");
            return new VideoProbeResult(ffmpeg.av_version_info(), codec->width, codec->height, count, firstFrameMeanLuma);
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&codec);
            ffmpeg.avformat_close_input(&format);
        }
    }

    internal static void Initialize()
    {
        lock (InitializationLock)
        {
            if (initialized) return;
            DynamicallyLoadedBindings.LibrariesPath = ResolveLibraryPath();
            DynamicallyLoadedBindings.ThrowErrorIfFunctionNotFound = true;
            DynamicallyLoadedBindings.Initialize();
            if (ffmpeg.avutil_version() >> 16 != 61 || ffmpeg.avcodec_version() >> 16 != 63
                || ffmpeg.avformat_version() >> 16 != 63)
                throw new InvalidOperationException("FFmpeg 原生库 ABI 与 9.x 绑定不一致。");
            initialized = true;
        }
    }

    private static string ResolveLibraryPath()
    {
        string normal = FFmpegBinaries.GetLibraryPath();
        if (!OperatingSystem.IsMacOS()) return normal;
        // Microsoft.macOS NativeAOT uses Contents/MacOS as the executable
        // base, while its bundler places NuGet dylibs in Contents/MonoBundle.
        string baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        DirectoryInfo? macOS = new DirectoryInfo(baseDirectory);
        DirectoryInfo? contents = macOS.Parent;
        if (macOS.Name == "MacOS" && contents?.Name == "Contents"
            && contents.Parent?.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) == true)
        {
            string monoBundle = Path.Combine(contents.FullName, "MonoBundle");
            if (File.Exists(Path.Combine(monoBundle, "libavutil.61.dylib"))) return monoBundle;
        }
        return normal;
    }

    private static void Drain(AVCodecContext* codec, AVFrame* frame, ref long count, ref int? firstFrameMeanLuma,
        Action<long, int>? frameLuma)
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_frame(codec, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            Check(result, "接收视频帧");
            if ((count == 0 || frameLuma is not null) && frame->width > 0 && frame->height > 0 && frame->data[0] != null
                && frame->linesize[0] >= frame->width
                && (frame->format == (int)AVPixelFormat.AV_PIX_FMT_YUV420P || frame->format == (int)AVPixelFormat.AV_PIX_FMT_NV12))
            {
                int total = 0;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int row = (int)((long)(2 * y + 1) * frame->height / 16);
                        int column = (int)((long)(2 * x + 1) * frame->width / 16);
                        total += frame->data[0][(nint)row * frame->linesize[0] + column];
                    }
                int luma = total / 64;
                if (count == 0) firstFrameMeanLuma = luma;
                frameLuma?.Invoke(count, luma);
            }
            count++;
            ffmpeg.av_frame_unref(frame);
        }
    }

    internal static void Check(int result, string operation)
    {
        if (result >= 0) return;
        byte* message = stackalloc byte[256];
        ffmpeg.av_strerror(result, message, 256);
        throw new InvalidDataException($"{operation}失败：{Marshal.PtrToStringUTF8((nint)message)} ({result})");
    }
}
