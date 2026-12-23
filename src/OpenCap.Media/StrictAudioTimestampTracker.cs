namespace OpenCap.Media;

/// <summary>Checks frame PTS against cumulative input duration, independent of resampler delay.</summary>
internal sealed class StrictAudioTimestampTracker
{
    private readonly int _inputRate, _outputRate;
    private readonly long _tolerance;
    private bool _seenFrame, _anchored;
    private long _epochStart, _inputFrames;

    internal StrictAudioTimestampTracker(int inputRate, int outputRate, int timeBaseNumerator, int timeBaseDenominator)
    {
        if (inputRate <= 0 || outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        _inputRate = inputRate;
        _outputRate = outputRate;
        if (timeBaseNumerator <= 0 || timeBaseDenominator <= 0)
            TimestampQuantumSamples = long.MaxValue;
        else
        {
            Int128 scaled = (Int128)timeBaseNumerator * outputRate;
            Int128 quantum = (scaled + timeBaseDenominator - 1) / timeBaseDenominator;
            TimestampQuantumSamples = quantum >= long.MaxValue ? long.MaxValue : Math.Max(1, (long)quantum);
        }
        // The relative position subtracts two independently rounded values.
        _tolerance = TimestampQuantumSamples == long.MaxValue ? long.MaxValue : TimestampQuantumSamples + 1;
    }

    internal long TimestampQuantumSamples { get; }
    internal long AllowedDeviationSamples => _tolerance;
    internal bool TimestampsComplete { get; private set; } = true;

    /// <returns>True when a new timestamped epoch must begin.</returns>
    internal bool Observe(long? position, int inputFrames)
    {
        if (inputFrames <= 0) throw new ArgumentOutOfRangeException(nameof(inputFrames));
        if (position is not long timestamp)
        {
            TimestampsComplete = false;
            _seenFrame = true;
            _anchored = false;
            _inputFrames = 0;
            return false;
        }

        bool discontinuity = false;
        if (_seenFrame)
        {
            if (!_anchored) discontinuity = true;
            else
            {
                long offset = checked((long)(((Int128)_inputFrames * _outputRate + _inputRate / 2) / _inputRate));
                long expected = checked(_epochStart + offset);
                discontinuity = Math.Abs((decimal)timestamp - expected) > _tolerance;
            }
        }
        if (!_seenFrame || discontinuity)
        {
            _epochStart = timestamp;
            _inputFrames = 0;
        }
        _inputFrames = checked(_inputFrames + inputFrames);
        _seenFrame = true;
        _anchored = true;
        return discontinuity;
    }
}
