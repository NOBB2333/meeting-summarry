namespace OpenCap.Media;

/// <summary>
/// Retains only the newest source-reported unchanged watermark. A queued or dropped
/// newer picture invalidates it until that exact picture has reached the encoder.
/// This class never invents a timestamp from a wall clock.
/// </summary>
public sealed class ConfirmedIdleFrame
{
    private readonly object _gate = new();
    private long _sourceSequence, _watermarkSequence, _watermark = -1, _lastOffered = -1;
    private long _invalidatedAtHost = -1;
    private bool _invalidated;

    public bool SourceInvalidated { get { lock (_gate) return _invalidated; } }

    public long BeginFrame(long hostTimestampMicroseconds)
    {
        if (hostTimestampMicroseconds is < 0) throw new ArgumentOutOfRangeException(nameof(hostTimestampMicroseconds));
        lock (_gate)
        {
            _watermark = -1;
            if (!_invalidated || hostTimestampMicroseconds > _invalidatedAtHost)
            {
                _invalidated = false;
                _invalidatedAtHost = -1;
            }
            return ++_sourceSequence;
        }
    }

    /// <summary>An unknown timestamp is an unresolvable barrier for this session.</summary>
    public void Invalidate(long? hostTimestampMicroseconds = null)
    {
        if (hostTimestampMicroseconds is < 0) throw new ArgumentOutOfRangeException(nameof(hostTimestampMicroseconds));
        lock (_gate)
        {
            _watermark = -1;
            _sourceSequence++;
            _invalidatedAtHost = Math.Max(_invalidatedAtHost, hostTimestampMicroseconds ?? long.MaxValue);
            _invalidated = true;
        }
    }

    /// <summary>Ignores a proven post-stop event; an event with no timestamp remains a barrier.</summary>
    public bool InvalidateUnlessAfterStop(long? hostTimestampMicroseconds, long? stopHostMicroseconds)
    {
        if (hostTimestampMicroseconds is < 0 || stopHostMicroseconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(hostTimestampMicroseconds));
        if (hostTimestampMicroseconds is long known && stopHostMicroseconds is long stop && known >= stop) return false;
        Invalidate(hostTimestampMicroseconds);
        return true;
    }

    public bool Offer(long timestampMicroseconds)
    {
        lock (_gate)
        {
            if (_sourceSequence == 0 || _invalidated || timestampMicroseconds < 0
                || (_lastOffered >= 0 && timestampMicroseconds - _lastOffered < 1_000_000)) return false;
            _lastOffered = timestampMicroseconds;
            _watermarkSequence = _sourceSequence;
            _watermark = timestampMicroseconds;
            return true;
        }
    }

    public bool TryTake(long encodedSequence, long lastTimestampMicroseconds, out long watermarkMicroseconds)
    {
        lock (_gate)
        {
            watermarkMicroseconds = _watermark;
            _watermark = -1;
            return watermarkMicroseconds > lastTimestampMicroseconds && encodedSequence > 0
                && encodedSequence == _watermarkSequence && encodedSequence == _sourceSequence;
        }
    }
}
