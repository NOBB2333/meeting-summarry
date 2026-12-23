using System.Diagnostics;

namespace OpenCap.Media;

/// <summary>
/// A serial capture producer and one encoder consumer share fixed planar PCM buffers. When the
/// queue is full, incoming frames are dropped and counted so the caller can report the gap.
/// </summary>
public sealed class BoundedPlanarAudioQueue : IDisposable
{
    public const int MaximumFramesPerBlock = 4096;
    public const int MaximumPendingBlocks = 64;
    private sealed class Slot
    {
        public float[] Left { get; } = new float[MaximumFramesPerBlock];
        public float[] Right { get; } = new float[MaximumFramesPerBlock];
        public int Frames { get; set; }
        public long Timestamp { get; set; }
        public bool? MicrophoneEligible { get; set; }
        public bool StartNewSegment { get; set; }
    }

    private readonly object _gate = new();
    private readonly Slot[] _slots;
    private readonly Queue<Slot> _available = new();
    private readonly Queue<Slot> _pending = new();
    private bool _copying;
    private bool _consuming;
    private bool _completed;
    private bool _disposed;
    private long _droppedFrames;

    public BoundedPlanarAudioQueue()
    {
        _slots = Enumerable.Range(0, MaximumPendingBlocks + 1).Select(_ => new Slot()).ToArray();
        foreach (Slot slot in _slots) _available.Enqueue(slot);
    }

    public long DroppedFrames { get { lock (_gate) return _droppedFrames; } }

    /// <summary>The caller owns the input and may reuse it immediately after this method returns.</summary>
    public bool Submit(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long startSample)
        => SubmitCore(left, right, startSample, null);

    /// <summary>Carries the producer's microphone-processing decision with the captured block.</summary>
    public bool Submit(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long startSample, bool? microphoneEligible,
        bool startNewSegment = false)
        => SubmitCore(left, right, startSample, null, microphoneEligible: microphoneEligible, startNewSegment: startNewSegment);

    /// <summary>After capture stops, wait for encoder capacity so buffered tail audio is not silently dropped.</summary>
    public bool SubmitForDrain(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long startSample, TimeSpan timeout,
        bool? microphoneEligible = null, bool startNewSegment = false)
    {
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
        return SubmitCore(left, right, startSample, timeout, microphoneEligible: microphoneEligible, startNewSegment: startNewSegment);
    }

    /// <summary>Queues a missing-range endpoint in order with samples; no audio frames are invented.</summary>
    public bool SubmitGapEnd(long endSample) => SubmitCore([], [], endSample, null, gapOnly: true);

    /// <summary>Queues a final missing-range endpoint while waiting for drain capacity.</summary>
    public bool SubmitGapEndForDrain(long endSample, TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
        return SubmitCore([], [], endSample, timeout, gapOnly: true);
    }

    private bool SubmitCore(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long startSample, TimeSpan? timeout,
        bool gapOnly = false, bool? microphoneEligible = null, bool startNewSegment = false)
    {
        if ((!gapOnly && (left.Length is < 1 or > MaximumFramesPerBlock)) || right.Length != left.Length || (gapOnly && left.Length != 0))
            throw new ArgumentException("音频块的双声道长度无效。", nameof(left));
        if (startSample < 0 || startSample > long.MaxValue - left.Length)
            throw new ArgumentOutOfRangeException(nameof(startSample));
        long began = timeout is null ? 0 : Stopwatch.GetTimestamp();
        Slot slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed) return false;
            if (_copying) throw new InvalidOperationException("音频必须由同一串行采集队列提交。");
            _copying = true;
            bool acquired = false;
            try
            {
                while (_pending.Count == MaximumPendingBlocks || _available.Count == 0)
                {
                    if (timeout is null) { _droppedFrames = checked(_droppedFrames + left.Length); return false; }
                    TimeSpan remaining = timeout.Value - Stopwatch.GetElapsedTime(began);
                    if (remaining <= TimeSpan.Zero || !Monitor.Wait(_gate, remaining)) return false;
                    if (_completed) return false;
                }
                slot = _available.Dequeue();
                acquired = true;
            }
            finally { if (!acquired) { _copying = false; Monitor.PulseAll(_gate); } }
        }
        bool copied = false, accepted = false;
        try
        {
            left.CopyTo(slot.Left);
            right.CopyTo(slot.Right);
            slot.Frames = left.Length;
            slot.Timestamp = startSample;
            slot.MicrophoneEligible = microphoneEligible;
            slot.StartNewSegment = startNewSegment;
            copied = true;
        }
        finally
        {
            lock (_gate)
            {
                _copying = false;
                if (copied && !_completed)
                {
                    _pending.Enqueue(slot);
                    accepted = true;
                    Monitor.PulseAll(_gate);
                }
                else { _available.Enqueue(slot); Monitor.PulseAll(_gate); }
            }
        }
        return accepted;
    }

    /// <summary>Blocks on an encoder worker. The channel memories are valid only inside the callback.</summary>
    public void Consume(Action<ReadOnlyMemory<float>, ReadOnlyMemory<float>, long> consumeBlock,
        Action? onIdle = null, int idleIntervalMilliseconds = 250, Action<long>? onGapEnd = null)
    {
        ArgumentNullException.ThrowIfNull(consumeBlock);
        ConsumeCore((left, right, timestamp, _, _) => consumeBlock(left, right, timestamp), onIdle, idleIntervalMilliseconds, onGapEnd);
    }

    public void ConsumeTagged(Action<ReadOnlyMemory<float>, ReadOnlyMemory<float>, long, bool?, bool> consumeBlock,
        Action<long>? onGapEnd = null, Action? onIdle = null, int idleIntervalMilliseconds = 250)
    {
        ArgumentNullException.ThrowIfNull(consumeBlock);
        ConsumeCore(consumeBlock, onIdle, idleIntervalMilliseconds, onGapEnd);
    }

    private void ConsumeCore(Action<ReadOnlyMemory<float>, ReadOnlyMemory<float>, long, bool?, bool> consumeBlock,
        Action? onIdle, int idleIntervalMilliseconds, Action<long>? onGapEnd)
    {
        if (onIdle is not null && (idleIntervalMilliseconds is < 20 or > 10_000))
            throw new ArgumentOutOfRangeException(nameof(idleIntervalMilliseconds));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_consuming) throw new InvalidOperationException("每个音频队列只能有一个消费者。");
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
                        if (onIdle is null) Monitor.Wait(_gate);
                        else if (!Monitor.Wait(_gate, idleIntervalMilliseconds) && _pending.Count == 0 && !_completed)
                        { idle = true; break; }
                    }
                    if (!idle)
                    {
                        if (_pending.Count == 0) return;
                        slot = _pending.Dequeue();
                    }
                }
                if (idle) { onIdle!(); continue; }
                if (slot is null) throw new InvalidOperationException("音频队列状态无效。");
                try
                {
                    if (slot.Frames == 0)
                        (onGapEnd ?? throw new InvalidOperationException("音频消费者未处理缺口事件。"))(slot.Timestamp);
                    else consumeBlock(slot.Left.AsMemory(0, slot.Frames), slot.Right.AsMemory(0, slot.Frames), slot.Timestamp,
                        slot.MicrophoneEligible, slot.StartNewSegment);
                }
                finally { lock (_gate) { _available.Enqueue(slot); Monitor.PulseAll(_gate); } }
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
            if (_copying || _consuming) throw new InvalidOperationException("必须先停止采集并等待音频编码线程退出。");
            _disposed = true;
            _completed = true;
            foreach (Slot slot in _slots) { Array.Clear(slot.Left); Array.Clear(slot.Right); }
            _available.Clear();
            _pending.Clear();
        }
    }
}
