namespace OpenCap.Media;

public enum AudioInputRoute { System, Microphone }
public readonly record struct AudioMixerPushResult(int AcceptedFrames, int LateFrames, int TooFarAheadFrames);

/// <summary>
/// A single-threaded, timestamp-addressed 48 kHz stereo mixer with a fixed two-second window.
/// Missing route samples become silence; data outside the current window is reported and dropped.
/// </summary>
public sealed class TimestampedStereoMixer
{
    public const int SampleRate = 48_000;
    public const int CapacityFrames = SampleRate * 2;
    private readonly float[] _samples = new float[CapacityFrames * 4];
    private readonly long[] _tags = new long[CapacityFrames];
    private long _cursor;

    public TimestampedStereoMixer() => Array.Fill(_tags, -1);
    public long Cursor => _cursor;

    public AudioMixerPushResult Push(AudioInputRoute route, long startSample, ReadOnlySpan<float> stereo)
    {
        if (route is not (AudioInputRoute.System or AudioInputRoute.Microphone)) throw new ArgumentOutOfRangeException(nameof(route));
        if (startSample < 0) throw new ArgumentOutOfRangeException(nameof(startSample));
        if (stereo.Length % 2 != 0) throw new ArgumentException("音频必须是交错双声道采样。", nameof(stereo));
        int frames = stereo.Length / 2;
        if (startSample > long.MaxValue - frames) throw new ArgumentOutOfRangeException(nameof(startSample));
        int accepted = 0, late = 0, ahead = 0;
        int routeOffset = route == AudioInputRoute.System ? 0 : 2;
        for (int index = 0; index < frames; index++)
        {
            long position = startSample + index;
            if (position < _cursor) { late++; continue; }
            if (position - _cursor >= CapacityFrames) { ahead++; continue; }
            int slot = (int)(position % CapacityFrames);
            int offset = slot * 4;
            if (_tags[slot] != position)
            {
                _tags[slot] = position;
                Array.Clear(_samples, offset, 4);
            }
            float left = stereo[2 * index];
            float right = stereo[2 * index + 1];
            _samples[offset + routeOffset] += float.IsFinite(left) ? left : 0;
            _samples[offset + routeOffset + 1] += float.IsFinite(right) ? right : 0;
            accepted++;
        }
        return new AudioMixerPushResult(accepted, late, ahead);
    }

    public void ClearRoute(AudioInputRoute route)
    {
        if (route is not (AudioInputRoute.System or AudioInputRoute.Microphone)) throw new ArgumentOutOfRangeException(nameof(route));
        int routeOffset = route == AudioInputRoute.System ? 0 : 2;
        for (int index = routeOffset; index < _samples.Length; index += 4)
        {
            _samples[index] = 0;
            _samples[index + 1] = 0;
        }
    }

    /// <summary>Writes the mixed signal; optional stems receive the un-limited, aligned input routes.</summary>
    public void Read(Span<float> mixed, Span<float> system = default, Span<float> microphone = default)
    {
        if (mixed.Length % 2 != 0) throw new ArgumentException("输出必须是交错双声道采样。", nameof(mixed));
        if ((!system.IsEmpty && system.Length != mixed.Length) || (!microphone.IsEmpty && microphone.Length != mixed.Length))
            throw new ArgumentException("独立音源与混音输出的长度必须一致。");
        if (mixed.Overlaps(system) || mixed.Overlaps(microphone) || system.Overlaps(microphone))
            throw new ArgumentException("混音和独立音源的输出缓冲区不能重叠。");
        int frames = mixed.Length / 2;
        if (_cursor > long.MaxValue - frames) throw new InvalidOperationException("音频时间轴超出范围。");
        for (int index = 0; index < frames; index++)
        {
            int slot = (int)(_cursor % CapacityFrames);
            int source = slot * 4;
            int target = index * 2;
            bool present = _tags[slot] == _cursor;
            float systemLeft = present ? _samples[source] : 0;
            float systemRight = present ? _samples[source + 1] : 0;
            float micLeft = present ? _samples[source + 2] : 0;
            float micRight = present ? _samples[source + 3] : 0;
            if (!system.IsEmpty) { system[target] = systemLeft; system[target + 1] = systemRight; }
            if (!microphone.IsEmpty) { microphone[target] = micLeft; microphone[target + 1] = micRight; }
            mixed[target] = SoftLimit(systemLeft + micLeft);
            mixed[target + 1] = SoftLimit(systemRight + micRight);
            _tags[slot] = -1;
            _cursor++;
        }
    }

    public static float SoftLimit(float value)
    {
        const float threshold = 0.85f;
        const float range = 1 - threshold;
        if (!float.IsFinite(value)) return 0;
        if (MathF.Abs(value) <= threshold) return value;
        float limited = MathF.Min(threshold + range * MathF.Tanh((MathF.Abs(value) - threshold) / range), 0.999999f);
        return MathF.CopySign(limited, value);
    }
}
