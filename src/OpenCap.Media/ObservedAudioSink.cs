using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Delivers best-effort live observations without allowing them to break media recording.</summary>
public sealed class ObservedAudioSink(IInterleavedAudioSink destination, IRecordedAudioObserver observer) : IInterleavedAudioSink
{
    private Exception? _observerError;
    private int _completed;
    public long AcceptedFrames => destination.AcceptedFrames;

    public void AppendSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        destination.AppendSamples(interleaved, startSample);
        if (_observerError is not null || Volatile.Read(ref _completed) != 0) return;
        try { observer.OnSamples(interleaved, startSample); }
        catch (Exception error) { _observerError = error; }
    }

    public void AppendSilence(int frames, long startSample)
    {
        destination.AppendSilence(frames, startSample);
        if (_observerError is not null || Volatile.Read(ref _completed) != 0) return;
        try { observer.OnGap(startSample, frames); }
        catch (Exception error) { _observerError = error; }
    }

    public void Complete(Exception? recordingError)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        try { observer.OnCompleted(AcceptedFrames, _observerError ?? recordingError); }
        catch (Exception) { }
    }
}
