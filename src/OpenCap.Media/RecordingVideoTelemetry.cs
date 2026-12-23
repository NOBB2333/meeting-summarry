using System.Diagnostics;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>
/// A single pending preview, produced by the encoder worker from an already captured frame.
/// A slow or hidden consumer cannot create a backlog or start a second capture session.
/// </summary>
public sealed class RecordingVideoTelemetry : IScreenFrameTelemetry
{
    private static readonly long PreviewIntervalTicks = Math.Max(1, Stopwatch.Frequency / 3);
    private readonly BoundedBgraFrameQueue _queue;
    private readonly Func<long> _captured, _encoded, _sourceDrops, _confirmedThrough;
    private readonly Func<long> _now;
    private readonly object _previewGate = new();
    private readonly int _sourceWidth, _sourceHeight;
    private readonly ScreenPreviewScaler _scaler;
    private byte[]? _preview;
    private long _lastPreviewAt = long.MinValue, _previewFrames, _previewTicks, _encoderSubmissions, _encoderTicks;
    private long _contentComparisons, _identicalFrames, _comparisonBypassedFrames, _contentComparisonTicks;
    private ScreenPreviewInfo _previewInfo;
    private int _enabled;
    private bool _pending;

    public RecordingVideoTelemetry(int width, int height, BoundedBgraFrameQueue queue,
        Func<long> captured, Func<long> encoded, Func<long> sourceDrops, Func<long> confirmedThrough)
        : this(width, height, queue, captured, encoded, sourceDrops, confirmedThrough, Stopwatch.GetTimestamp) { }

    internal RecordingVideoTelemetry(int width, int height, BoundedBgraFrameQueue queue,
        Func<long> captured, Func<long> encoded, Func<long> sourceDrops, Func<long> confirmedThrough, Func<long> now)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(encoded);
        ArgumentNullException.ThrowIfNull(sourceDrops);
        ArgumentNullException.ThrowIfNull(confirmedThrough);
        ArgumentNullException.ThrowIfNull(now);
        (_sourceWidth, _sourceHeight, _queue, _captured, _encoded, _sourceDrops, _confirmedThrough) =
            (width, height, queue, captured, encoded, sourceDrops, confirmedThrough);
        _now = now;
        _scaler = new ScreenPreviewScaler(width, height);
    }

    public bool PreviewEnabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set
        {
            lock (_previewGate)
            {
                Volatile.Write(ref _enabled, value ? 1 : 0);
                if (!value) { _pending = false; Interlocked.Exchange(ref _lastPreviewAt, long.MinValue); }
            }
        }
    }

    /// <summary>Called by the serial encoder worker before returning the queue buffer.</summary>
    public void PublishPreview(ReadOnlySpan<byte> pixels, int stride, long timestampMicroseconds)
    {
        if (!PreviewEnabled) return;
        long now = _now();
        long last = Interlocked.Read(ref _lastPreviewAt);
        if (last != long.MinValue && now >= last && now - last < PreviewIntervalTicks) return;
        if (stride < checked(_sourceWidth * 4) || (long)stride * _sourceHeight > pixels.Length)
            throw new ArgumentException("预览画面的步长或缓冲区长度无效。", nameof(pixels));
        lock (_previewGate)
        {
            if (!PreviewEnabled) return;
            long started = Stopwatch.GetTimestamp();
            _preview ??= new byte[_scaler.ByteLength];
            _previewInfo = _scaler.Scale(pixels, stride, _preview, timestampMicroseconds);
            _pending = true;
            Interlocked.Exchange(ref _lastPreviewAt, now);
            Interlocked.Increment(ref _previewFrames);
            Interlocked.Add(ref _previewTicks, Stopwatch.GetTimestamp() - started);
        }
    }

    public bool TryCopyPreview(Span<byte> destination, out ScreenPreviewInfo info)
    {
        lock (_previewGate)
        {
            info = default;
            if (!PreviewEnabled || !_pending || _preview is null) return false;
            if (destination.Length < _preview.Length) throw new ArgumentException("预览目标缓冲区太小。", nameof(destination));
            _preview.AsSpan().CopyTo(destination);
            info = _previewInfo;
            _pending = false;
            return true;
        }
    }

    public void RecordEncoderSubmission(long elapsedTicks)
    {
        Interlocked.Increment(ref _encoderSubmissions);
        Interlocked.Add(ref _encoderTicks, Math.Max(0, elapsedTicks));
    }

    public void RecordContentComparison(bool compared, bool identical, bool bypassed, long elapsedTicks)
    {
        if (compared) Interlocked.Increment(ref _contentComparisons);
        if (identical) Interlocked.Increment(ref _identicalFrames);
        if (bypassed) Interlocked.Increment(ref _comparisonBypassedFrames);
        Interlocked.Add(ref _contentComparisonTicks, Math.Max(0, elapsedTicks));
    }

    public string GetCoalescingNotice()
    {
        if (!IdenticalFrameCoalescer.IsSupported(_sourceWidth, _sourceHeight))
            return "画面超过动态比较内存上限，按实际采集帧编码。";
        return $"逐像素相同的采集帧合并 {Interlocked.Read(ref _identicalFrames)} 帧；变化频繁时直接编码 {Interlocked.Read(ref _comparisonBypassedFrames)} 帧。";
    }

    public ScreenFrameMetrics GetFrameMetrics()
    {
        BgraQueueMetrics queue = _queue.GetMetrics();
        return new(_captured(), _encoded(), _sourceDrops(), queue.DroppedFrames, queue.PendingFrames, queue.PeakPendingFrames,
            queue.CopiedFrames, queue.CopiedBytes, queue.CopyTicks, queue.DequeuedFrames, queue.QueueWaitTicks,
            Interlocked.Read(ref _previewFrames), Interlocked.Read(ref _previewTicks),
            Interlocked.Read(ref _encoderSubmissions), Interlocked.Read(ref _encoderTicks), _confirmedThrough(), Stopwatch.Frequency,
            IdenticalFrameCoalescer.IsSupported(_sourceWidth, _sourceHeight), Interlocked.Read(ref _contentComparisons),
            Interlocked.Read(ref _identicalFrames), Interlocked.Read(ref _comparisonBypassedFrames), Interlocked.Read(ref _contentComparisonTicks));
    }
}
