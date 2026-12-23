using System.Diagnostics;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Stores only input level statistics; stale or stopped input reads as silence.</summary>
public sealed class InputAudioMeter
{
    private long _packed;
    private long _updatedAt;

    public void Submit(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long timestamp)
    {
        if (left.Length == 0 || left.Length != right.Length) throw new ArgumentException("输入电平的声道长度无效。", nameof(left));
        if (timestamp <= 0) throw new ArgumentOutOfRangeException(nameof(timestamp));
        double sum = 0;
        float peak = 0;
        for (int i = 0; i < left.Length; i++)
        {
            float l = float.IsFinite(left[i]) ? Math.Clamp(left[i], -1, 1) : 0;
            float r = float.IsFinite(right[i]) ? Math.Clamp(right[i], -1, 1) : 0;
            sum += (double)l * l + (double)r * r;
            peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
        }
        float rms = (float)Math.Sqrt(sum / (left.Length * 2d));
        long packed = (uint)BitConverter.SingleToInt32Bits(rms) | ((long)(uint)BitConverter.SingleToInt32Bits(peak) << 32);
        Interlocked.Exchange(ref _packed, packed);
        Volatile.Write(ref _updatedAt, timestamp);
    }

    public AudioInputLevel Read(long now)
    {
        long updated = Volatile.Read(ref _updatedAt);
        if (updated <= 0 || now < updated || now - updated > Stopwatch.Frequency / 2) return default;
        long packed = Interlocked.Read(ref _packed);
        return new AudioInputLevel(BitConverter.Int32BitsToSingle(unchecked((int)packed)),
            BitConverter.Int32BitsToSingle(unchecked((int)(packed >> 32))));
    }

    public void Reset()
    {
        Volatile.Write(ref _updatedAt, 0);
        Interlocked.Exchange(ref _packed, 0);
    }
}
