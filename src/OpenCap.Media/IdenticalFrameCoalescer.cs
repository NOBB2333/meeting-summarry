namespace OpenCap.Media;

/// <summary>
/// Removes only byte-identical packed BGRA pictures. A changed picture is always emitted at
/// its capture time; a checksum or a thumbnail is never used as proof that it is unchanged.
/// This policy runs on the encoder worker, not on the native capture callback.
/// </summary>
public sealed class IdenticalFrameCoalescer : IDisposable
{
    // Three other full-sized buffers are held by BoundedBgraFrameQueue. Keep the extra
    // snapshot to at most 32 MiB and the four buffers within the queue's 512 MiB budget.
    private const long MaximumBaselineBytes = 32L * 1024 * 1024;
    private const long MaximumAllBuffersBytes = 512L * 1024 * 1024;
    private const int BusyChangeThreshold = 8;
    private const long BusyBypassMicroseconds = 2_000_000;
    private readonly int _frameBytes;
    private readonly bool _supported;
    private byte[]? _baseline;
    private bool _hasBaseline, _disposed;
    private int _consecutiveChanges;
    private long _bypassUntil;

    public IdenticalFrameCoalescer(int width, int height)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
        long bytes = checked((long)width * height * 4);
        _supported = IsSupported(width, height);
        _frameBytes = _supported ? checked((int)bytes) : 0;
    }

    public static bool IsSupported(int width, int height)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192) return false;
        long bytes = (long)width * height * 4;
        return bytes <= MaximumBaselineBytes && bytes * 4 <= MaximumAllBuffersBytes;
    }

    /// <summary>
    /// Returns true only when the whole frame matches the previous frame. When changes are
    /// frequent, temporarily bypass comparison and encode every frame to bound CPU work.
    /// The input contains no row padding, as guaranteed by the frame queue.
    /// </summary>
    public bool IsIdentical(ReadOnlySpan<byte> pixels, long timestampMicroseconds, out bool compared, out bool bypassed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (timestampMicroseconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampMicroseconds));
        compared = false;
        bypassed = !_supported || timestampMicroseconds < _bypassUntil;
        if (bypassed) return false;
        if (pixels.Length != _frameBytes) throw new ArgumentException("动态帧率需要紧密排列的 BGRA 画面。", nameof(pixels));
        _baseline ??= GC.AllocateUninitializedArray<byte>(_frameBytes);
        if (_hasBaseline)
        {
            compared = true;
            if (pixels.SequenceEqual(_baseline)) { _consecutiveChanges = 0; return true; }
        }
        pixels.CopyTo(_baseline);
        _hasBaseline = true;
        if (compared && ++_consecutiveChanges >= BusyChangeThreshold)
        {
            _bypassUntil = timestampMicroseconds > long.MaxValue - BusyBypassMicroseconds
                ? long.MaxValue : timestampMicroseconds + BusyBypassMicroseconds;
            _consecutiveChanges = 0;
            _hasBaseline = false;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_baseline is not null) Array.Clear(_baseline);
        _baseline = null;
    }
}
