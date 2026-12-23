using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using OpenCap.Core.Recording;

namespace OpenCap.Speech;

public sealed record OnlineSpeakerProgress(OnlineSpeakerSnapshot? Snapshot, string Status, bool ReplaceSameRevision = false);
public sealed class OnlineSpeakerStartException(string message, Exception innerException) : InvalidOperationException(message, innerException);

internal interface IOnlineSpeakerBackend : IDisposable
{
    string LibrarySha256 { get; }
    string LibraryVersion { get; }
    void Push(ReadOnlySpan<float> mono);
    OnlineSpeakerSnapshot Snapshot(long inputEndSample, bool finish, long elapsedMs, long lastPushMs, long pendingFrames);
    bool VerifyFiles(CancellationToken token);
}

/// <summary>A bounded, opt-in worker with a persistent NeMo stream; capture never waits for inference.</summary>
public sealed class OnlineSpeakerSession : IRecordedAudioObserver, IDisposable
{
    private const int BlockFrames = 4800;
    public const string ExpectedModelSha256 = OnlineSpeakerNemoBackend.ModelHash;
    private readonly record struct Frame(float[] Samples, int Frames, long Start);
    private readonly object _gate = new();
    private readonly Channel<Frame> _queue = Channel.CreateBounded<Frame>(new BoundedChannelOptions(80)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RecordedOnlineSpeakers> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IProgress<OnlineSpeakerProgress>? _progress;
    private readonly List<AudioGapRange> _gaps = [];
    private bool _broken, _producerDone, _cancelled, _gapsTruncated;
    private long _observedEnd, _expectedEnd = -1, _dropped;
    private string? _reason;
    private Exception? _recordingError;

    private OnlineSpeakerSession(Func<IOnlineSpeakerBackend> create, IProgress<OnlineSpeakerProgress>? progress)
    {
        _progress = progress;
        _ = Task.Factory.StartNew(() => Consume(create), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public Task<RecordedOnlineSpeakers> Completion => _completion.Task;

    public static async Task<OnlineSpeakerSession> StartAsync(string trustedLibrary, string model,
        IProgress<OnlineSpeakerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await StartCoreAsync(() => new OnlineSpeakerNemoBackend(trustedLibrary, model, CancellationToken.None),
            progress, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<OnlineSpeakerSession> StartCoreAsync(Func<IOnlineSpeakerBackend> create,
        IProgress<OnlineSpeakerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = new OnlineSpeakerSession(create, progress);
        try { await session._ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false); return session; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            session.Cancel();
            try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException error)
            { throw new OnlineSpeakerStartException("在线说话人模型加载尚未退出，请重新启动应用后再录制。", error); }
            throw;
        }
        catch { session.Cancel(); throw; }
    }

    public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        if (startSample < 0 || interleaved.Length % 2 != 0) throw new ArgumentException("在线说话人输入必须为媒体时间轴上的双声道 PCM。");
        int total = interleaved.Length / 2;
        string? notice = null;
        lock (_gate)
        {
            if (_producerDone) return;
            for (int offset = 0; offset < total; offset += BlockFrames)
            {
                int count = Math.Min(BlockFrames, total - offset);
                long start = checked(startSample + offset), end = checked(start + count);
                _observedEnd = Math.Max(_observedEnd, end);
                if (_broken || _cancelled)
                {
                    _dropped = SaturatingAdd(_dropped, count);
                    AddGap(start, end);
                    continue;
                }
                float[] samples = ArrayPool<float>.Shared.Rent(count * 2);
                interleaved.Slice(offset * 2, count * 2).CopyTo(samples);
                if (!_queue.Writer.TryWrite(new Frame(samples, count, start)))
                {
                    Array.Clear(samples, 0, count * 2); ArrayPool<float>.Shared.Return(samples);
                    _dropped = SaturatingAdd(_dropped, count); AddGap(start, end);
                    const string message = "在线说话人处理跟不上音频，后续分段保留为未确定。";
                    if (BreakLocked(message)) notice = message;
                }
            }
        }
        if (notice is not null) Report(null, notice);
    }

    public void OnGap(long startSample, int frames)
    {
        if (startSample < 0 || frames < 0) throw new ArgumentOutOfRangeException(nameof(startSample));
        if (frames == 0) return;
        bool changed;
        const string message = "在线说话人输入存在缺口，后续分段保留为未确定。";
        lock (_gate)
        {
            if (_producerDone) return;
            long end = checked(startSample + frames);
            _observedEnd = Math.Max(_observedEnd, end);
            AddGap(startSample, end);
            changed = BreakLocked(message);
        }
        if (changed) Report(null, message);
    }

    public void OnCompleted(long endSample, Exception? error)
    {
        lock (_gate)
        {
            if (_producerDone) return;
            _producerDone = true; _expectedEnd = endSample; _recordingError = error;
            _queue.Writer.TryComplete(); _ended.TrySetResult(true);
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_cancelled) return;
            _cancelled = true;
            if (!_producerDone) { _producerDone = true; _expectedEnd = _observedEnd; }
            _reason ??= "在线说话人已取消。";
            _queue.Writer.TryComplete(); _ended.TrySetResult(true);
        }
    }

    /// <summary>Stop accepting new audio and drain the queued prefix without stopping the recording.</summary>
    public void StopEarly()
    {
        lock (_gate)
        {
            if (_producerDone) return;
            _producerDone = true; _expectedEnd = _observedEnd;
            _reason ??= "用户已提前停止在线说话人；后续录音没有说话人分析。";
            _queue.Writer.TryComplete(); _ended.TrySetResult(true);
        }
    }

    public void Dispose() => Cancel();

    private void Consume(Func<IOnlineSpeakerBackend> create)
    {
        IOnlineSpeakerBackend? backend = null;
        OnlineSpeakerSnapshot? latest = null;
        long expected = 0, lastPush = 0, maxPush = 0, snapshotCount = 0;
        long? firstSegment = null;
        var history = new Queue<OnlineSpeakerRevisionEvidence>();
        var watch = Stopwatch.StartNew();
        var mono = new float[BlockFrames];
        bool initialized = false, verified = false, nativeFinished = false;
        try
        {
            backend = create();
            initialized = true;
            _ready.TrySetResult(true);
            Report(null, "在线说话人实验已启动；匿名编号和身份需要核对。");
            long nextReport = 96_000;
            while (_queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_queue.Reader.TryRead(out Frame frame))
                {
                    try
                    {
                        bool interrupted;
                        lock (_gate) interrupted = _cancelled || _reason is not null && frame.Start > expected;
                        if (interrupted || frame.Start != expected)
                        {
                            bool changed;
                            const string message = "在线说话人输入不连续，后续分段保留为未确定。";
                            lock (_gate)
                            {
                                if (frame.Start > expected) AddGap(expected, frame.Start);
                                AddGap(frame.Start, checked(frame.Start + frame.Frames));
                                _dropped = SaturatingAdd(_dropped, frame.Frames);
                                changed = BreakLocked(message);
                            }
                            if (changed) Report(null, message);
                            continue;
                        }
                        for (int i = 0; i < frame.Frames; i++)
                        {
                            float left = frame.Samples[2 * i], right = frame.Samples[2 * i + 1];
                            if (!float.IsFinite(left) || !float.IsFinite(right))
                                throw new InvalidDataException("说话人音频含无效采样，后续输入未用于模型。");
                            mono[i] = left * 0.5f + right * 0.5f;
                        }
                        long started = Stopwatch.GetTimestamp();
                        backend.Push(mono.AsSpan(0, frame.Frames));
                        lastPush = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        maxPush = Math.Max(maxPush, lastPush);
                        expected = checked(expected + frame.Frames);
                        if (expected >= nextReport)
                        {
                            long pending;
                            lock (_gate) pending = Math.Max(0, _observedEnd - expected);
                            latest = backend.Snapshot(expected, false, watch.ElapsedMilliseconds, lastPush, pending);
                            snapshotCount++;
                            RecordRevision(history, latest);
                            if (firstSegment is null && latest.Intervals.Count > 0) firstSegment = watch.ElapsedMilliseconds;
                            Report(latest, "在线匿名分段可能继续修订，姓名和身份均需核对。");
                            nextReport = checked(expected + 96_000);
                        }
                    }
                    finally
                    {
                        Array.Clear(frame.Samples, 0, frame.Frames * 2);
                        ArrayPool<float>.Shared.Return(frame.Samples);
                        Array.Clear(mono);
                    }
                }
            }
            bool cancelled;
            lock (_gate) cancelled = _cancelled;
            if (!cancelled)
            {
                long pending;
                lock (_gate) pending = Math.Max(0, _observedEnd - expected);
                latest = backend.Snapshot(expected, true, watch.ElapsedMilliseconds, lastPush, pending);
                snapshotCount++;
                RecordRevision(history, latest);
                if (firstSegment is null && latest.Intervals.Count > 0) firstSegment = watch.ElapsedMilliseconds;
                nativeFinished = true;
            }
            verified = backend.VerifyFiles(CancellationToken.None);
            if (!verified)
            {
                const string message = "在线模型或动态库在运行期间发生变化，结果仅保留为未核验数据。";
                SetReason(message);
                if (latest is not null) Report(latest with { Finished = false, Intervals = [] }, message, replaceSameRevision: true);
            }
        }
        catch (Exception error)
        {
            if (!initialized) _ready.TrySetException(error);
            else
            {
                SetReason("在线说话人未完成：" + error.Message);
                lock (_gate) { _broken = true; _queue.Writer.TryComplete(); }
                try { if (backend is not null) verified = backend.VerifyFiles(CancellationToken.None); }
                catch (Exception) { verified = false; }
                if (!verified && latest is not null)
                    Report(latest with { Finished = false, Intervals = [] }, "在线说话人结果未通过最终核验。", replaceSameRevision: true);
            }
        }
        finally
        {
            while (_queue.Reader.TryRead(out Frame frame))
            {
                lock (_gate) { AddGap(frame.Start, checked(frame.Start + frame.Frames)); _dropped = SaturatingAdd(_dropped, frame.Frames); }
                Array.Clear(frame.Samples, 0, frame.Frames * 2); ArrayPool<float>.Shared.Return(frame.Samples);
            }
            try { backend?.Dispose(); }
            catch (Exception error) { SetReason("在线说话人资源释放失败：" + error.Message); verified = false; }
            Array.Clear(mono);
            if (initialized) _ended.Task.GetAwaiter().GetResult();
            RecordedOnlineSpeakers result;
            lock (_gate)
            {
                long end = Math.Max(_observedEnd, Math.Max(0, _expectedEnd));
                if (end > expected) AddGap(expected, end);
                if (_recordingError is not null) _reason ??= "录制输入未完整结束：" + _recordingError.Message;
                if (_expectedEnd < expected) _reason ??= "在线说话人输入终点无法核验。";
                AudioGapRange[] gaps = MergeGaps();
                bool complete = initialized && nativeFinished && verified && !_cancelled && _reason is null && expected == end && gaps.Length == 0;
                result = new RecordedOnlineSpeakers
                {
                    ModelSha256 = OnlineSpeakerNemoBackend.ModelHash,
                    LibrarySha256 = backend?.LibrarySha256 ?? "",
                    LibraryVersion = backend?.LibraryVersion ?? "",
                    FilesVerifiedAfterUse = verified,
                    Revision = latest?.Revision ?? 0,
                    InputEndSample = expected,
                    ExpectedEndSample = end,
                    DroppedFrames = _dropped,
                    GapCount = gaps.Length + (_gapsTruncated ? 1 : 0),
                    GapsTruncated = _gapsTruncated,
                    Gaps = gaps,
                    Finished = complete,
                    Cancelled = _cancelled,
                    IncompleteReason = complete ? null : _reason ?? "在线说话人输入不完整。",
                    ElapsedMilliseconds = watch.ElapsedMilliseconds,
                    LastPushMilliseconds = lastPush,
                    MaximumPushMilliseconds = maxPush,
                    FirstSegmentMilliseconds = firstSegment,
                    SnapshotCount = snapshotCount,
                    RevisionHistoryTruncated = snapshotCount > history.Count,
                    RevisionHistory = history.ToArray(),
                    PendingFrames = Math.Max(0, end - expected),
                    Intervals = latest?.Intervals.ToArray() ?? []
                };
            }
            if (initialized)
            {
                var terminal = latest is null ? null : latest with
                { Finished = result.Finished, Intervals = verified ? latest.Intervals : [] };
                Report(terminal, result.Finished ? "在线说话人已排空；匿名身份仍需核对。" : result.IncompleteReason!,
                    replaceSameRevision: !verified);
            }
            _completion.TrySetResult(result);
        }
    }

    private void Report(OnlineSpeakerSnapshot? snapshot, string message, bool replaceSameRevision = false)
    { try { _progress?.Report(new OnlineSpeakerProgress(snapshot, message, replaceSameRevision)); } catch (Exception) { } }

    private void SetReason(string message) { lock (_gate) _reason ??= message; Report(null, message); }

    private bool BreakLocked(string reason)
    {
        if (_broken) return false;
        _broken = true; _reason ??= reason; _queue.Writer.TryComplete();
        return true;
    }

    private void AddGap(long start, long end)
    {
        if (start < 0 || end <= start) return;
        if (_gaps.Count > 0 && start >= _gaps[^1].StartSample && start <= _gaps[^1].EndSample)
            _gaps[^1] = new AudioGapRange(_gaps[^1].StartSample, Math.Max(end, _gaps[^1].EndSample));
        else if (_gaps.Count < 64) _gaps.Add(new AudioGapRange(start, end));
        else _gapsTruncated = true;
    }

    private AudioGapRange[] MergeGaps()
    {
        var result = new List<AudioGapRange>();
        foreach (AudioGapRange gap in _gaps.OrderBy(item => item.StartSample).ThenBy(item => item.EndSample))
        {
            if (result.Count > 0 && gap.StartSample <= result[^1].EndSample)
                result[^1] = new AudioGapRange(result[^1].StartSample, Math.Max(result[^1].EndSample, gap.EndSample));
            else result.Add(gap);
        }
        return result.ToArray();
    }

    private static long SaturatingAdd(long value, int amount) => value > long.MaxValue - amount ? long.MaxValue : value + amount;

    private static void RecordRevision(Queue<OnlineSpeakerRevisionEvidence> history, OnlineSpeakerSnapshot snapshot)
    {
        if (history.Count == 512) history.Dequeue();
        history.Enqueue(new OnlineSpeakerRevisionEvidence(snapshot.Revision, snapshot.InputEndSample, snapshot.ElapsedMilliseconds,
            snapshot.LastPushMilliseconds, snapshot.PendingFrames, snapshot.Intervals.Count,
            OnlineSpeakerEvidence.IntervalsFingerprint(snapshot.Intervals), snapshot.Finished));
    }
}

/// <summary>Isolates recording observers so one consumer cannot silence another consumer.</summary>
public sealed class RecordingObserverFanout(params IRecordedAudioObserver[] observers) : IRecordedAudioObserver
{
    private readonly bool[] _failed = new bool[observers.Length];
    public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        for (int i = 0; i < observers.Length; i++)
        {
            if (_failed[i]) continue;
            try { observers[i].OnSamples(interleaved, startSample); }
            catch (Exception error) { Fail(i, startSample, error); }
        }
    }
    public void OnGap(long startSample, int frames)
    {
        for (int i = 0; i < observers.Length; i++)
        {
            if (_failed[i]) continue;
            try { observers[i].OnGap(startSample, frames); }
            catch (Exception error) { Fail(i, startSample, error); }
        }
    }
    public void OnCompleted(long endSample, Exception? error)
    {
        for (int i = 0; i < observers.Length; i++)
            if (!_failed[i]) { try { observers[i].OnCompleted(endSample, error); } catch (Exception) { } }
    }
    private void Fail(int index, long at, Exception error)
    {
        _failed[index] = true;
        try { observers[index].OnCompleted(at, error); } catch (Exception) { }
    }
}
