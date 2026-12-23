namespace OpenCap.Media;

/// <summary>Maps one monotonic capture clock onto a timeline that excludes paused intervals.</summary>
public sealed class PauseAdjustedClock
{
    private readonly object _gate = new();
    private long _removed;
    private long _pausedAt = -1;
    private long _resumedAt = -1;
    private long _stopCutoff = -1;
    private bool _stopped;

    public bool IsPaused { get { lock (_gate) return _pausedAt >= 0; } }

    public void Pause(long now)
    {
        lock (_gate)
        {
            EnsureRunning(now);
            if (_pausedAt >= 0) throw new InvalidOperationException("录制已经暂停。");
            _pausedAt = now;
        }
    }

    public void Resume(long now)
    {
        lock (_gate)
        {
            EnsureRunning(now);
            if (_pausedAt < 0) throw new InvalidOperationException("录制没有暂停。");
            if (now < _pausedAt) throw new InvalidDataException("采集时钟发生倒退。");
            _removed = checked(_removed + now - _pausedAt);
            _pausedAt = -1;
            _resumedAt = now;
        }
    }

    public bool TryMap(long timestamp, out long adjusted)
    {
        lock (_gate)
        {
            adjusted = 0;
            if (timestamp < 0) throw new ArgumentOutOfRangeException(nameof(timestamp));
            if (_stopped || _pausedAt >= 0 || timestamp < _resumedAt) return false;
            adjusted = checked(timestamp - _removed);
            if (adjusted < 0) throw new InvalidDataException("采集时间早于已移除的暂停时长。");
            return true;
        }
    }

    public long Stop(long now)
    {
        lock (_gate)
        {
            EnsureRunning(now);
            if (_pausedAt >= 0 && now < _pausedAt) throw new InvalidDataException("采集时钟发生倒退。");
            long end = _pausedAt >= 0 ? _pausedAt : now;
            if (end < _removed) throw new InvalidDataException("录制时间轴无效。");
            _stopCutoff = end;
            _stopped = true;
            return end - _removed;
        }
    }

    /// <summary>Maps a frame submitted before stop while a bounded GPU readback is draining.</summary>
    public bool TryMapBeforeStop(long timestamp, out long adjusted)
    {
        lock (_gate)
        {
            adjusted = 0;
            if (timestamp < 0) throw new ArgumentOutOfRangeException(nameof(timestamp));
            if (!_stopped || timestamp < _resumedAt || timestamp >= _stopCutoff || timestamp < _removed) return false;
            adjusted = timestamp - _removed;
            return true;
        }
    }

    /// <summary>Maps a live or queued pre-stop sample and returns its adjusted stop boundary atomically.</summary>
    public bool TryMapCapture(long timestamp, out long adjusted, out long? stop)
    {
        lock (_gate)
        {
            adjusted = 0;
            stop = null;
            if (timestamp < 0) throw new ArgumentOutOfRangeException(nameof(timestamp));
            if (_stopped)
            {
                if (timestamp < _resumedAt || timestamp >= _stopCutoff || timestamp < _removed) return false;
                adjusted = timestamp - _removed;
                stop = _stopCutoff - _removed;
                return true;
            }
            if (_pausedAt >= 0 || timestamp < _resumedAt) return false;
            adjusted = checked(timestamp - _removed);
            if (adjusted < 0) throw new InvalidDataException("采集时间早于已移除的暂停时长。");
            return true;
        }
    }

    private void EnsureRunning(long now)
    {
        if (_stopped) throw new InvalidOperationException("录制已经停止。");
        if (now < 0 || now < _resumedAt) throw new InvalidDataException("采集时钟发生倒退。");
    }
}
