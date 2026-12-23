namespace OpenCap.Media;

/// <summary>Downmixes the timeline's stereo PCM to one channel without changing frame timestamps.</summary>
public sealed class StereoToMonoAudioSink(IInterleavedAudioSink destination) : IInterleavedAudioSink
{
    private readonly float[] _mono = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    public long AcceptedFrames => destination.AcceptedFrames;

    public void AppendSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        if ((interleaved.Length & 1) != 0) throw new ArgumentException("立体声音频必须包含完整采样帧。", nameof(interleaved));
        int frames = interleaved.Length / 2;
        for (int offset = 0; offset < frames; offset += _mono.Length)
        {
            int count = Math.Min(_mono.Length, frames - offset);
            try
            {
                for (int index = 0; index < count; index++)
                {
                    float left = interleaved[(offset + index) * 2], right = interleaved[(offset + index) * 2 + 1];
                    if (!float.IsFinite(left) || !float.IsFinite(right)) throw new ArgumentException("音频包含无效采样。", nameof(interleaved));
                    _mono[index] = left * .5f + right * .5f;
                }
                destination.AppendSamples(_mono.AsSpan(0, count), checked(startSample + offset));
            }
            finally { Array.Clear(_mono, 0, count); }
        }
    }

    public void AppendSilence(int frames, long startSample) => destination.AppendSilence(frames, startSample);
}
