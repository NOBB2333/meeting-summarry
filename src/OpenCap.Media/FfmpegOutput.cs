using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>Owns FFmpeg custom output IO without closing the caller's stream.</summary>
internal sealed unsafe class FfmpegOutput : IDisposable
{
    private sealed class State(Stream stream, CancellationToken cancellation)
    {
        public Stream Stream { get; } = stream;
        public CancellationToken Cancellation { get; } = cancellation;
        public Exception? Error { get; set; }
    }

    private readonly State _state;
    private GCHandle _handle;
    private AVIOContext* _context;

    public FfmpegOutput(Stream stream, CancellationToken cancellation = default, bool seekable = false)
    {
        if (seekable && !stream.CanSeek) throw new ArgumentException("输出流必须支持定位。", nameof(stream));
        _state = new State(stream, cancellation);
        _handle = GCHandle.Alloc(_state);
        byte* buffer = null;
        try
        {
            buffer = (byte*)ffmpeg.av_malloc(32 * 1024);
            if (buffer is null) throw new OutOfMemoryException();
            var write = new avio_alloc_context_write_packet_func
            {
                Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, byte*, int, int>)&Write
            };
            var seek = seekable ? new avio_alloc_context_seek_func
            {
                Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, long, int, long>)&Seek
            } : default;
            _context = ffmpeg.avio_alloc_context(buffer, 32 * 1024, 1, (void*)GCHandle.ToIntPtr(_handle), default, write, seek);
            if (_context is null) throw new OutOfMemoryException();
            buffer = null;
        }
        catch
        {
            if (buffer is not null) ffmpeg.av_free(buffer);
            if (_handle.IsAllocated) _handle.Free();
            throw;
        }
    }

    public AVIOContext* Context => _context is null ? throw new ObjectDisposedException(nameof(FfmpegOutput)) : _context;
    public void Check(int result, string operation)
    {
        _state.Cancellation.ThrowIfCancellationRequested();
        if (_state.Error is not null) throw new IOException("写入媒体输出流失败。", _state.Error);
        FfmpegVideoProbe.Check(result, operation);
    }
    public void Flush()
    {
        ffmpeg.avio_flush(Context);
        Check(Context->error, "写入媒体输出流");
    }
    public void FlushWithoutThrowing()
    {
        if (_context is not null) ffmpeg.avio_flush(_context);
    }
    public void Dispose()
    {
        if (_context is not null)
        {
            ffmpeg.av_free(_context->buffer);
            _context->buffer = null;
            AVIOContext* context = _context;
            ffmpeg.avio_context_free(&context);
            _context = null;
        }
        if (_handle.IsAllocated) _handle.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Write(void* opaque, byte* buffer, int size)
    {
        var state = (State)GCHandle.FromIntPtr((nint)opaque).Target!;
        if (state.Cancellation.IsCancellationRequested) return ffmpeg.AVERROR_EXIT;
        try { state.Stream.Write(new ReadOnlySpan<byte>(buffer, size)); return size; }
        catch (Exception error) { state.Error ??= error; return ffmpeg.AVERROR_EXTERNAL; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(void* opaque, long offset, int whence)
    {
        var state = (State)GCHandle.FromIntPtr((nint)opaque).Target!;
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
}
