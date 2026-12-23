using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Scales captured system PCM before the existing soft limiter; microphone samples are not passed here.</summary>
public static class SystemAudioGainProcessor
{
    public static void Apply(Span<float> left, Span<float> right, float gain)
    {
        SystemAudioGainState.Validate(gain);
        if (left.Length != right.Length) throw new ArgumentException("系统声音双声道长度不一致。");
        if (gain == 1) return;
        for (int i = 0; i < left.Length; i++)
        {
            left[i] *= gain;
            right[i] *= gain;
        }
    }
}
