namespace OpenCap.Core.Recording;

/// <summary>An operating-system device identifier and a label; IDs are local to this computer.</summary>
public sealed record AudioDevice(string Id, string Name);

/// <summary>The request and the endpoint actually opened are deliberately separate.</summary>
public sealed record AudioDeviceRouteStatus(string? RequestedId, string? ActualId, string? ActualName, string State, string? Detail);

/// <summary>Implemented only when a recorder can enumerate and honor a device selection.</summary>
public interface IAudioDeviceSelector
{
    /// <summary>Null follows the system default. A non-null ID must never fall back to another device.</summary>
    string? RequestedDeviceId { get; set; }
    AudioDeviceRouteStatus? DeviceStatus { get; }
    Task<IReadOnlyList<AudioDevice>> GetDevicesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Thread-safe per-recorder state; a late callback cannot overwrite a newer session.</summary>
public sealed class AudioDeviceRouteState
{
    private readonly object _gate = new();
    private string? _requested;
    private AudioDeviceRouteStatus? _status;
    private long _generation;

    public string? RequestedId
    {
        get { lock (_gate) return _requested; }
        set
        {
            if (value is { Length: > 4096 } || value is not null && (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)))
                throw new ArgumentException("音频设备 ID 无效。", nameof(value));
            lock (_gate) _requested = value;
        }
    }
    public AudioDeviceRouteStatus? Status { get { lock (_gate) return _status; } }
    public (long Generation, string? RequestedId) Begin()
    {
        lock (_gate)
        {
            long generation = ++_generation;
            _status = new(_requested, null, null, "starting", null);
            return (generation, _requested);
        }
    }
    public void Report(long generation, string? actualId, string? actualName, string state, string? detail = null)
    {
        lock (_gate)
            if (generation == _generation && _status is not null && (_status.State != "failed" || state == "failed"))
                _status = _status with { ActualId = actualId, ActualName = actualName, State = state, Detail = detail };
    }
}
