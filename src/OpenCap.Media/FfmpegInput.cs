using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>Owns FFmpeg's custom IO, never the caller's already-open seekable stream.</summary>
internal sealed unsafe class FfmpegInput : IDisposable
{
    private sealed class InputState(Stream stream, CancellationToken cancellation)
    {
        public Stream Stream { get; } = stream;
        public CancellationToken Cancellation { get; } = cancellation;
        public Exception? Error { get; set; }
    }

    private readonly InputState _state;
    private GCHandle _handle;
    private AVFormatContext* _format;
    private AVIOContext* _io;

    private FfmpegInput(InputState state, GCHandle handle, AVFormatContext* format, AVIOContext* io)
    {
        _state = state;
        _handle = handle;
        _format = format;
        _io = io;
    }

    public AVFormatContext* Format => _format is null ? throw new ObjectDisposedException(nameof(FfmpegInput)) : _format;

    public static FfmpegInput Open(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("媒体输入必须可读取且可定位。", nameof(source));
        cancellationToken.ThrowIfCancellationRequested();
        source.Position = 0;
        FfmpegVideoProbe.Initialize();
        var state = new InputState(source, cancellationToken);
        GCHandle handle = GCHandle.Alloc(state);
        AVIOContext* io = null;
        AVFormatContext* format = null;
        byte* buffer = null;
        bool opened = false;
        try
        {
            buffer = (byte*)ffmpeg.av_malloc(32 * 1024);
            if (buffer is null) throw new OutOfMemoryException();
            var read = new avio_alloc_context_read_packet_func { Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, byte*, int, int>)&Read };
            var seek = new avio_alloc_context_seek_func { Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, long, int, long>)&Seek };
            io = ffmpeg.avio_alloc_context(buffer, 32 * 1024, 0, (void*)GCHandle.ToIntPtr(handle), read, default, seek);
            if (io is null) throw new OutOfMemoryException();
            buffer = null;
            format = ffmpeg.avformat_alloc_context();
            if (format is null) throw new OutOfMemoryException();
            format->pb = io;
            format->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            format->probesize = 5_000_000;
            format->max_analyze_duration = 5_000_000;
            format->max_streams = 256;
            // Concat and other formats can create child contexts, so both an explicit
            // single-file format list and a protocol whitelist are required.
            FfmpegVideoProbe.Check(ffmpeg.av_opt_set(format, "protocol_whitelist", "opencap-no-external-protocol", 0), "限制媒体协议");
            FfmpegVideoProbe.Check(ffmpeg.av_opt_set(format, "format_whitelist",
                "mov,matroska,wav,mp3,flac,ogg,aac,avi,mpeg,mpegts,asf,aiff,caf,w64,wv,ape,ac3,eac3,dts,amr", 0), "限制媒体格式");
            format->io_open = new AVFormatContext_io_open_func
            {
                Pointer = (nint)(delegate* unmanaged[Cdecl]<AVFormatContext*, AVIOContext**, byte*, int, AVDictionary**, int>)&RejectExternalOpen
            };
            format->interrupt_callback = new AVIOInterruptCB
            {
                callback = new AVIOInterruptCB_callback_func { Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, int>)&Interrupt },
                opaque = (void*)GCHandle.ToIntPtr(handle)
            };
            int result = ffmpeg.avformat_open_input(&format, "", null, null);
            opened = result >= 0;
            ThrowInputError(state);
            FfmpegVideoProbe.Check(result, "打开媒体流");
            result = ffmpeg.avformat_find_stream_info(format, null);
            ThrowInputError(state);
            FfmpegVideoProbe.Check(result, "读取媒体流信息");
            var input = new FfmpegInput(state, handle, format, io);
            handle = default;
            format = null;
            io = null;
            return input;
        }
        finally
        {
            if (opened && format is not null) ffmpeg.avformat_close_input(&format);
            else if (format is not null) ffmpeg.avformat_free_context(format);
            FreeIo(io);
            if (buffer is not null) ffmpeg.av_free(buffer);
            if (handle.IsAllocated) handle.Free();
        }
    }

    public void Check(int result, string operation)
    {
        ThrowIfFailed();
        FfmpegVideoProbe.Check(result, operation);
    }

    public void ThrowIfFailed() => ThrowInputError(_state);

    public void Dispose()
    {
        if (_format is not null)
        {
            AVFormatContext* format = _format;
            _format = null;
            ffmpeg.avformat_close_input(&format);
        }
        if (_io is not null)
        {
            FreeIo(_io);
            _io = null;
        }
        if (_handle.IsAllocated) _handle.Free();
    }

    private static void FreeIo(AVIOContext* io)
    {
        if (io is null) return;
        ffmpeg.av_free(io->buffer);
        io->buffer = null;
        ffmpeg.avio_context_free(&io);
    }

    private static void ThrowInputError(InputState state)
    {
        state.Cancellation.ThrowIfCancellationRequested();
        if (state.Error is not null) throw new IOException("读取媒体流失败。", state.Error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(void* opaque, byte* buffer, int size)
    {
        var state = (InputState)GCHandle.FromIntPtr((nint)opaque).Target!;
        if (state.Cancellation.IsCancellationRequested) return ffmpeg.AVERROR_EXIT;
        try
        {
            int read = state.Stream.Read(new Span<byte>(buffer, size));
            return read == 0 ? ffmpeg.AVERROR_EOF : read;
        }
        catch (Exception error) { state.Error ??= error; return ffmpeg.AVERROR_EXTERNAL; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(void* opaque, long offset, int whence)
    {
        var state = (InputState)GCHandle.FromIntPtr((nint)opaque).Target!;
        if (state.Cancellation.IsCancellationRequested) return ffmpeg.AVERROR_EXIT;
        try
        {
            whence &= ~ffmpeg.AVSEEK_FORCE;
            if (whence == ffmpeg.AVSEEK_SIZE) return state.Stream.Length;
            if (whence is < 0 or > 2) return ffmpeg.AVERROR_EXTERNAL;
            return state.Stream.Seek(offset, (SeekOrigin)whence);
        }
        catch (Exception error) { state.Error ??= error; return ffmpeg.AVERROR_EXTERNAL; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Interrupt(void* opaque)
    {
        var state = (InputState)GCHandle.FromIntPtr((nint)opaque).Target!;
        return state.Cancellation.IsCancellationRequested ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RejectExternalOpen(AVFormatContext* format, AVIOContext** io, byte* url, int flags, AVDictionary** options)
        => ffmpeg.AVERROR_EXTERNAL;
}
