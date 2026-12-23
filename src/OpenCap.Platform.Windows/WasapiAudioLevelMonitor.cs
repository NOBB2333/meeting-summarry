using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;

namespace OpenCap.Platform.Windows;

/// <summary>Reads WASAPI audio packets on a background thread purely for idle level metering.</summary>
internal sealed class WasapiAudioLevelMonitorSession : IAudioLevelMonitorSession
{
    private const int BlockFrames = 480;
    private readonly CancellationTokenSource _stop = new();
    private readonly InputAudioMeter _meter = new();
    private readonly Func<float>? _gain;
    private readonly bool _loopback;
    private readonly string? _requestedDevice;
    private readonly Thread _thread;
    private volatile string? _error;
    private int _disposed;

    public WasapiAudioLevelMonitorSession(bool loopback, string? requestedDevice, Func<float>? gain = null)
    {
        _loopback = loopback;
        _requestedDevice = string.IsNullOrWhiteSpace(requestedDevice) ? null : requestedDevice;
        _gain = gain;
        _thread = new Thread(Run) { IsBackground = true, Name = loopback ? "opencap-wasapi-system-meter" : "opencap-wasapi-mic-meter" };
        _thread.Start();
    }

    public AudioInputLevel InputLevel => Volatile.Read(ref _disposed) != 0 ? default : _meter.Read(Stopwatch.GetTimestamp());
    public string? Error => _error;

    private void Run()
    {
        var left = new float[BlockFrames];
        var right = new float[BlockFrames];
        try
        {
            using var source = new WasapiPacketSource(_loopback, _requestedDevice, failureChanged: message => _error = message);
            while (!_stop.IsCancellationRequested)
            {
                CapturedAudioPacket packet = source.Read(left, right, _stop.Token);
                if (packet.Frames <= 0) continue;
                int frames = Math.Min(packet.Frames, BlockFrames);
                if (_gain is { } getGain)
                {
                    float gain = Math.Clamp(getGain(), 0.25f, 4f);
                    if (Math.Abs(gain - 1f) > 0.001f)
                    {
                        for (int i = 0; i < frames; i++)
                        {
                            left[i] = Math.Clamp(left[i] * gain, -1f, 1f);
                            right[i] = Math.Clamp(right[i] * gain, -1f, 1f);
                        }
                    }
                }
                _meter.Submit(left.AsSpan(0, frames), right.AsSpan(0, frames), Stopwatch.GetTimestamp());
                if (_error is not null) _error = null;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { _error = error.Message; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        if (Thread.CurrentThread != _thread && _thread.IsAlive)
            _thread.Join(TimeSpan.FromMilliseconds(500));
        _meter.Reset();
        _stop.Dispose();
    }
}
