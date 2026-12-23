using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>
/// Serializes synthetic black boundaries and real frames on the existing shared clock and fixed
/// BGRA encoder queue. A resumed picture is not asserted until a real source frame is accepted.
/// </summary>
public sealed class SynchronizedBlackoutController(SharedRecordingClock clock, BoundedBgraFrameQueue frames)
{
    private readonly List<ScreenBlackoutInterval> _completed = [];
    private long _lastSubmitted = -1, _start = -1, _resumeAfter = -1;
    private bool _muted, _waiting;
    public bool IsBlackout { get { lock (clock.Gate) return _muted; } }
    public bool WaitingForVideoFrame { get { lock (clock.Gate) return _waiting; } }
    public bool HasBlackout { get { lock (clock.Gate) return _start >= 0 || _completed.Count != 0; } }
    public long? OpenStartMicroseconds { get { lock (clock.Gate) return _start >= 0 ? _start : null; } }
    public bool SuppressSource { get { lock (clock.Gate) return _muted; } }

    public void SetBlackout(bool enabled)
    {
        lock (clock.Gate)
        {
            if (enabled && _muted || !enabled && !_muted) return;
            long time = clock.CaptureBoundary().AdjustedMicroseconds;
            if (time <= _lastSubmitted) throw new InvalidOperationException("切换时钟未超过已接收的画面，未切换。");
            if (enabled)
            {
                // A cancelled resume has not produced a real frame and remains the same black interval.
                if (_waiting) { _waiting = false; _muted = true; return; }
                if (_completed.Count >= 4096) throw new InvalidOperationException("画面切换次数超过安全上限。");
                if (_lastSubmitted < 0) throw new InvalidOperationException("尚无已确认的画面，不能切换到黑屏。");
                if (!frames.SubmitBlack(time, protectedFrame: true))
                    throw new InvalidOperationException("画面切换边界正在排队，请稍后重试。");
                _lastSubmitted = _start = time;
                _muted = true;
            }
            else
            {
                _muted = false;
                _waiting = true;
                _resumeAfter = time;
            }
        }
    }

    /// <summary>Call under the same clock gate when a native source has a complete BGRA frame.</summary>
    public bool CanAccept(long hostMicroseconds, out long adjustedMicroseconds)
    {
        lock (clock.Gate)
        {
            adjustedMicroseconds = 0;
            if (_muted || !clock.TryMap(hostMicroseconds, out long time) || time <= _lastSubmitted
                || _waiting && time < _resumeAfter) return false;
            adjustedMicroseconds = time;
            return true;
        }
    }

    public bool Submit(ReadOnlySpan<byte> pixels, int stride, long hostMicroseconds, long sequence = 0)
    {
        lock (clock.Gate)
        {
            if (!CanAccept(hostMicroseconds, out long time)) return false;
            bool accepted = _waiting ? frames.SubmitBoundary(pixels, stride, time, sequence) : frames.Submit(pixels, stride, time, sequence);
            if (!accepted) return false;
            _lastSubmitted = time;
            if (_waiting)
            {
                _completed.Add(new ScreenBlackoutInterval(_start, time));
                _start = _resumeAfter = -1;
                _waiting = false;
            }
            return true;
        }
    }

    /// <summary>Orders a source-confirmed idle watermark against capture and control boundaries.</summary>
    public bool TryReserveSourceWatermark(long adjustedMicroseconds)
    {
        lock (clock.Gate)
        {
            if (_muted || _waiting || adjustedMicroseconds <= _lastSubmitted) return false;
            _lastSubmitted = adjustedMicroseconds;
            return true;
        }
    }

    /// <summary>Synthetic black is known at this clock time even if the native source is idle.</summary>
    public void ConfirmBlack()
    {
        lock (clock.Gate)
        {
            if (!_muted && !_waiting || clock.IsPaused || clock.StopHostMicroseconds is not null) return;
            long time = clock.CaptureBoundary().AdjustedMicroseconds;
            if (time <= _lastSubmitted) return;
            if (frames.SubmitBlack(time, protectedFrame: false)) _lastSubmitted = time;
        }
    }

    public IReadOnlyList<ScreenBlackoutInterval> Snapshot(long? adjustedStop = null)
    {
        lock (clock.Gate)
        {
            var intervals = new List<ScreenBlackoutInterval>(_completed);
            if (_start >= 0 && adjustedStop is long stop)
            {
                if (stop <= _start) throw new InvalidDataException("黑屏时段与停止时间不一致。");
                intervals.Add(new ScreenBlackoutInterval(_start, stop));
            }
            return intervals;
        }
    }
}
