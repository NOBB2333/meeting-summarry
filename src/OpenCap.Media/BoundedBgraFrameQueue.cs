using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenCap.Media;

public readonly record struct BgraQueueMetrics(long DroppedFrames, int PendingFrames, int PeakPendingFrames,
    long CopiedFrames, long CopiedBytes, long CopyTicks, long DequeuedFrames, long QueueWaitTicks);

/// <summary>
/// A single-producer, single-consumer queue with two pending frames and three reusable buffers.
/// When the encoder falls behind, the oldest pending frame is replaced, never the frame in use.
/// Complete the producer and wait for Consume to return before disposing the queue.
/// </summary>
public sealed class BoundedBgraFrameQueue : IDisposable
{
    private sealed class Slot(int size)
    {
        public byte[] Pixels { get; } = new byte[size];
        public long Timestamp { get; set; }
        public long QueuedAt { get; set; }
        public long Sequence { get; set; }
        public bool Protected { get; set; }
    }

    private const long MaximumBufferBytes = 512L * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Slot[] _slots;
    private readonly Queue<Slot> _available = new();
    private readonly Queue<Slot> _pending = new();
    private readonly int _rowBytes;
    private readonly int _height;
    private bool _copying;
    private bool _consuming;
    private bool _completed;
    private bool _disposed;
    private bool _wakeRequested;
    private long _dropped;
    private long _submitted;
    private long _copied, _copiedBytes, _copyTicks, _dequeued, _queueWaitTicks;
    private int _peakPending;

    public BoundedBgraFrameQueue(int width, int height)
    {
        if (width is < 2 or > 8192 || height is < 2 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(width));
        _rowBytes = checked(width * 4);
        _height = height;
        int frameBytes = checked(_rowBytes * height);
        if ((long)frameBytes * 3 > MaximumBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(width), "原始画面超过录制缓冲区上限，请选择更小的目标。");
        _slots = [new Slot(frameBytes), new Slot(frameBytes), new Slot(frameBytes)];
        foreach (Slot slot in _slots) _available.Enqueue(slot);
    }

    public long DroppedFrames { get { lock (_gate) return _dropped; } }
    public long SubmittedFrames { get { lock (_gate) return _submitted; } }
    public BgraQueueMetrics GetMetrics()
    {
        lock (_gate) return new(_dropped, _pending.Count, _peakPending, _copied, _copiedBytes, _copyTicks,
            _dequeued, _queueWaitTicks);
    }

    /// <summary>Copies the frame before returning. The platform must call this from one serial capture queue.</summary>
    public bool Submit(ReadOnlySpan<byte> pixels, int sourceStride, long timestampMicroseconds, long sequence = 0)
        => SubmitCore(pixels, sourceStride, timestampMicroseconds, sequence, protectedFrame: false, black: false);

    /// <summary>A control boundary is never evicted by a later ordinary capture frame.</summary>
    public bool SubmitBoundary(ReadOnlySpan<byte> pixels, int sourceStride, long timestampMicroseconds, long sequence = 0)
        => SubmitCore(pixels, sourceStride, timestampMicroseconds, sequence, protectedFrame: true, black: false);

    /// <summary>Fills an owned queue buffer with opaque black without another full-frame allocation.</summary>
    public bool SubmitBlack(long timestampMicroseconds, bool protectedFrame, long sequence = 0)
        => SubmitCore([], _rowBytes, timestampMicroseconds, sequence, protectedFrame, black: true);

    private bool SubmitCore(ReadOnlySpan<byte> pixels, int sourceStride, long timestampMicroseconds, long sequence, bool protectedFrame, bool black)
    {
        if (!black && (sourceStride < _rowBytes || (long)sourceStride * _height > pixels.Length))
            throw new ArgumentException("BGRA 画面步长或缓冲区长度无效。", nameof(pixels));
        if (timestampMicroseconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampMicroseconds));
        Slot slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed) return false;
            if (_copying) throw new InvalidOperationException("采集画面必须由同一串行队列提交。");
            _copying = true;
            if (_pending.Count == 2)
            {
                // Two protected boundaries may be waiting for the encoder. Dropping an
                // incoming frame is safer than erasing a black/video transition.
                Slot? replacement = null;
                int count = _pending.Count;
                for (int i = 0; i < count; i++)
                {
                    Slot candidate = _pending.Dequeue();
                    if (replacement is null && !candidate.Protected) replacement = candidate;
                    else _pending.Enqueue(candidate);
                }
                if (replacement is null) { _copying = false; _dropped++; return false; }
                slot = replacement;
                _dropped++;
            }
            else if (!_available.TryDequeue(out slot!))
            {
                _copying = false;
                _dropped++;
                return false;
            }
        }
        bool copied = false;
        bool accepted = false;
        long copyStarted = Stopwatch.GetTimestamp();
        long copyTicks = 0;
        try
        {
            if (black)
            {
                // Fill whole BGRA pixels at once; the shared clock gate also protects audio
                // timestamp ordering, so a per-byte loop would delay audio callbacks at 4K.
                uint opaqueBlack = BitConverter.IsLittleEndian ? 0xff000000u : 0x000000ffu;
                MemoryMarshal.Cast<byte, uint>(slot.Pixels.AsSpan()).Fill(opaqueBlack);
            }
            else if (sourceStride == _rowBytes) pixels[..slot.Pixels.Length].CopyTo(slot.Pixels);
            else
                for (int row = 0; row < _height; row++)
                    pixels.Slice(row * sourceStride, _rowBytes).CopyTo(slot.Pixels.AsSpan(row * _rowBytes, _rowBytes));
            slot.Timestamp = timestampMicroseconds;
            slot.Sequence = sequence;
            slot.Protected = protectedFrame;
            copied = true;
            copyTicks = Stopwatch.GetTimestamp() - copyStarted;
        }
        finally
        {
            lock (_gate)
            {
                _copying = false;
                if (copied)
                {
                    _copied++;
                    _copiedBytes += slot.Pixels.Length;
                    _copyTicks += copyTicks;
                }
                if (copied && !_completed)
                {
                    slot.QueuedAt = Stopwatch.GetTimestamp();
                    _pending.Enqueue(slot);
                    _peakPending = Math.Max(_peakPending, _pending.Count);
                    _submitted++;
                    accepted = true;
                    Monitor.PulseAll(_gate);
                }
                else _available.Enqueue(slot);
            }
        }
        return accepted;
    }

    /// <summary>Blocks on a dedicated worker until completion; the frame memory is valid only during the callback.</summary>
    public void Consume(Action<ReadOnlyMemory<byte>, long> consumeFrame, Action? onIdle = null, int idleIntervalMilliseconds = 100)
    {
        ArgumentNullException.ThrowIfNull(consumeFrame);
        Consume((pixels, timestamp, _) => consumeFrame(pixels, timestamp), onIdle, idleIntervalMilliseconds);
    }

    /// <summary>The sequence identifies the source frame even if older queue entries were evicted.</summary>
    public void Consume(Action<ReadOnlyMemory<byte>, long, long> consumeFrame, Action? onIdle = null, int idleIntervalMilliseconds = 100)
    {
        ArgumentNullException.ThrowIfNull(consumeFrame);
        if (onIdle is not null && (idleIntervalMilliseconds is < 20 or > 10_000))
            throw new ArgumentOutOfRangeException(nameof(idleIntervalMilliseconds));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_consuming) throw new InvalidOperationException("每个采集队列只能有一个消费者。");
            _consuming = true;
        }
        try
        {
            while (true)
            {
                Slot? slot = null;
                bool idle = false;
                lock (_gate)
                {
                    while (_pending.Count == 0 && !_completed)
                    {
                        if (_wakeRequested && onIdle is not null) { _wakeRequested = false; idle = true; break; }
                        if (onIdle is null) Monitor.Wait(_gate);
                        else if (!Monitor.Wait(_gate, idleIntervalMilliseconds) && _pending.Count == 0 && !_completed)
                        { idle = true; break; }
                    }
                    if (!idle)
                    {
                        if (_pending.Count == 0) return;
                        slot = _pending.Dequeue();
                        _dequeued++;
                        _queueWaitTicks += Stopwatch.GetTimestamp() - slot.QueuedAt;
                    }
                }
                if (idle) { onIdle!(); continue; }
                if (slot is null) throw new InvalidOperationException("画面队列状态无效。");
                try { consumeFrame(slot.Pixels, slot.Timestamp, slot.Sequence); }
                finally { lock (_gate) _available.Enqueue(slot); }
            }
        }
        finally
        {
            lock (_gate)
            {
                _consuming = false;
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>Asks the consumer to inspect an out-of-band source watermark once the queue is empty.</summary>
    public void WakeConsumer()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed) return;
            _wakeRequested = true;
            Monitor.PulseAll(_gate);
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _completed = true;
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_copying || _consuming) throw new InvalidOperationException("必须先停止采集并等待编码线程退出。");
            _disposed = true;
            _completed = true;
            foreach (Slot slot in _slots) Array.Clear(slot.Pixels);
            _pending.Clear();
            _available.Clear();
        }
    }
}
