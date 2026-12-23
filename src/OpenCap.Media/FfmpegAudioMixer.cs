using System.Collections.Concurrent;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

public sealed record AudioMixResult(long OutputFrames, long FirstGapFrames, long SecondGapFrames,
    long FirstDroppedFrames, long SecondDroppedFrames, long SecondOffsetMilliseconds);

/// <summary>Decodes two bounded streams to 48 kHz stereo and writes a fragmented AAC mix.</summary>
public static class FfmpegAudioMixer
{
    private const int BlockFrames = 4096;
    private const long MaximumFrames = 48_000L * 60 * 60 * 24;

    public static AudioMixResult Mix(Stream first, Stream second, Stream destination, long secondOffsetMilliseconds,
        CancellationToken cancellationToken = default, AudioEncodingOptions? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(destination);
        if (secondOffsetMilliseconds is < -600_000 or > 600_000) throw new ArgumentOutOfRangeException(nameof(secondOffsetMilliseconds));
        long offset = checked(secondOffsetMilliseconds * 48);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        encoding ??= AudioEncodingOptions.Default;
        using var writer = new FfmpegFragmentedM4aWriter(destination, encoding.Channels, checked(encoding.BitRateKbps * 1000));
        IInterleavedAudioSink output = encoding.Channels == 1 ? new StereoToMonoAudioSink(writer) : writer;
        var mixer = new TimestampedStereoMixer();
        float[] mixed = new float[BlockFrames * 2];
        long lastEnd = 0;
        Lane? firstLane = null, secondLane = null;
        try
        {
            firstLane = new Lane(first, Math.Max(0, -offset), cancellation);
            secondLane = new Lane(second, Math.Max(0, offset), cancellation);
            firstLane.Advance();
            secondLane.Advance();
            while (firstLane.Current is not null || secondLane.Current is not null || mixer.Cursor < lastEnd)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                long limit = checked(mixer.Cursor + BlockFrames);
                PushAvailable(firstLane, AudioInputRoute.System, mixer, limit, ref lastEnd);
                PushAvailable(secondLane, AudioInputRoute.Microphone, mixer, limit, ref lastEnd);
                int frames = firstLane.Current is null && secondLane.Current is null
                    ? (int)Math.Min(BlockFrames, lastEnd - mixer.Cursor) : BlockFrames;
                if (frames <= 0) break;
                mixer.Read(mixed.AsSpan(0, frames * 2));
                output.AppendSamples(mixed.AsSpan(0, frames * 2), writer.AcceptedFrames);
                Array.Clear(mixed, 0, frames * 2);
            }
            if (firstLane.Frames == 0 || secondLane.Frames == 0 || writer.AcceptedFrames == 0)
                throw new InvalidDataException("两条音频都必须包含可解码的采样。");
            cancellationToken.ThrowIfCancellationRequested();
            writer.Complete();
            return new AudioMixResult(writer.AcceptedFrames, firstLane.GapFrames, secondLane.GapFrames,
                firstLane.DroppedFrames, secondLane.DroppedFrames, secondOffsetMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Exception? failure = firstLane?.Failure ?? secondLane?.Failure;
            throw new IOException("音频解码未完成。", failure);
        }
        finally
        {
            cancellation.Cancel();
            firstLane?.Dispose();
            secondLane?.Dispose();
            Array.Clear(mixed);
        }
    }

    private static void PushAvailable(Lane lane, AudioInputRoute route, TimestampedStereoMixer mixer, long limit, ref long lastEnd)
    {
        while (lane.Current is { } block && block.StartSample < limit)
        {
            int frames = block.Samples.Length / 2;
            AudioMixerPushResult pushed = mixer.Push(route, block.StartSample, block.Samples);
            lane.DroppedFrames = checked(lane.DroppedFrames + pushed.LateFrames + pushed.TooFarAheadFrames);
            if (pushed.AcceptedFrames != frames) throw new InvalidDataException("音频时间倒退或超过混音缓冲范围。");
            lastEnd = Math.Max(lastEnd, checked(block.StartSample + frames));
            lane.Advance();
        }
    }

    private sealed class Lane : IDisposable
    {
        private readonly BlockingCollection<DecodedAudioBlock> _blocks = new(8);
        private readonly CancellationTokenSource _cancellation;
        private readonly Task<DecodedAudioInfo> _worker;
        private long _expected;
        private bool _ended;
        private Exception? _failure;
        public Lane(Stream source, long shift, CancellationTokenSource cancellation)
        {
            _cancellation = cancellation;
            _expected = shift;
            _worker = Task.Factory.StartNew(() => Decode(source, shift), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public DecodedAudioBlock? Current { get; private set; }
        public long Frames { get; private set; }
        public long GapFrames { get; private set; }
        public long DroppedFrames { get; set; }
        public Exception? Failure => Volatile.Read(ref _failure);

        private DecodedAudioInfo Decode(Stream source, long shift)
        {
            try
            {
                return FfmpegAudioDecoder.DecodeStereo(source, null, block =>
                {
                    try
                    {
                        if (!block.TimelineAnchored || block.StartSample < 0 || block.Samples.Length % 2 != 0)
                            throw new InvalidDataException("音频缺少可确认的媒体时间基准。");
                        int total = block.Samples.Length / 2;
                        for (int offset = 0; offset < total; offset += BlockFrames)
                        {
                            _cancellation.Token.ThrowIfCancellationRequested();
                            int frames = Math.Min(BlockFrames, total - offset);
                            long start = checked(block.StartSample + shift + offset);
                            if (start < 0 || start + frames > MaximumFrames) throw new InvalidDataException("音频时间超出混音范围。");
                            float[] copy = block.Samples.AsSpan(offset * 2, frames * 2).ToArray();
                            try { _blocks.Add(new DecodedAudioBlock(start, block.Generation, true, copy), _cancellation.Token); }
                            catch { Array.Clear(copy); throw; }
                        }
                    }
                    finally { Array.Clear(block.Samples); }
                }, _cancellation.Token);
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException) Volatile.Write(ref _failure, error);
                _cancellation.Cancel();
                throw;
            }
            finally { _blocks.CompleteAdding(); }
        }

        public void Advance()
        {
            if (Current is not null) Array.Clear(Current.Samples);
            Current = null;
            if (_ended) return;
            DecodedAudioBlock next;
            try { next = _blocks.Take(_cancellation.Token); }
            catch (InvalidOperationException)
            {
                DecodedAudioInfo info = _worker.GetAwaiter().GetResult();
                if (!info.ContainerOriginKnown) throw new InvalidDataException("音频缺少可确认的媒体时间基准。");
                _ended = true;
                return;
            }
            long end = checked(next.StartSample + next.Samples.Length / 2);
            if (next.StartSample < _expected)
            {
                Array.Clear(next.Samples);
                throw new InvalidDataException("音频时间戳发生重叠或倒退。");
            }
            long gap = next.StartSample - _expected;
            if (gap > 48_000L * 60) { Array.Clear(next.Samples); throw new InvalidDataException("音频缺口超过一分钟，无法安全推断混音时间轴。"); }
            GapFrames = checked(GapFrames + gap);
            Frames = checked(Frames + next.Samples.Length / 2);
            _expected = end;
            Current = next;
        }

        public void Dispose()
        {
            if (Current is not null) Array.Clear(Current.Samples);
            try { _worker.Wait(TimeSpan.FromSeconds(15)); } catch (AggregateException) { }
            if (!_worker.IsCompleted)
            {
                _ = _worker.ContinueWith(task => { _ = task.Exception; ClearQueue(); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return;
            }
            ClearQueue();
        }

        private void ClearQueue()
        {
            while (_blocks.TryTake(out DecodedAudioBlock? block)) Array.Clear(block.Samples);
            _blocks.Dispose();
        }
    }
}
