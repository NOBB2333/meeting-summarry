using AwAUI.Threading;

namespace OpenCap.App.Shell;

/// <summary>UI-thread dispatcher bridging AwAUI's IDispatcher and headless unit tests.</summary>
public static class UiDispatcher
{
    private static IDispatcher? s_dispatcher;

    public static void Attach(IDispatcher? dispatcher) => s_dispatcher = dispatcher;

    public static bool CheckAccess()
    {
        IDispatcher? dispatcher = s_dispatcher;
        if (dispatcher is not null)
            return dispatcher.CheckAccess();
        return true;
    }

    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        IDispatcher? dispatcher = s_dispatcher;
        if (dispatcher is not null)
            dispatcher.Post(action);
        else
            action();
    }

    public static Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception error)
            {
                tcs.TrySetException(error);
            }
        });
        return tcs.Task;
    }
}

/// <summary>Lightweight repeating timer delivering ticks on <see cref="UiDispatcher"/>.</summary>
public sealed class UiTimer : IDisposable
{
    private Timer? _timer;
    private TimeSpan _interval = TimeSpan.FromMilliseconds(250);
    private int _disposed;
    private int _pending;

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            _interval = value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : value;
            if (IsEnabled)
                _timer?.Change(_interval, _interval);
        }
    }

    public bool IsEnabled { get; private set; }

    public event EventHandler? Tick;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        IsEnabled = true;
        if (_timer is null)
            _timer = new Timer(OnTimerCallback, null, _interval, _interval);
        else
            _timer.Change(_interval, _interval);
    }

    public void Stop()
    {
        IsEnabled = false;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnTimerCallback(object? state)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _pending, 1) != 0)
            return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            if (IsEnabled && Volatile.Read(ref _disposed) == 0)
                Tick?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        IsEnabled = false;
        _timer?.Dispose();
        _timer = null;
    }
}
