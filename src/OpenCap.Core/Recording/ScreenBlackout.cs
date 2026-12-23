namespace OpenCap.Core.Recording;

/// <summary>Black interval on the shared, pause-adjusted host clock; endpoints are not wall time.</summary>
public sealed record ScreenBlackoutInterval(long StartMicroseconds, long EndMicroseconds);

/// <summary>Changes picture visibility without restarting the encoder or audio capture.</summary>
public interface IScreenBlackoutSession
{
    bool CanSetBlackout { get; }
    bool IsBlackout { get; }
    bool WaitingForVideoFrame { get; }
    bool HasBlackout { get; }
    IReadOnlyList<ScreenBlackoutInterval> BlackoutIntervals { get; }
    // A crash before a verified resume/stop must retain this as an open interval.
    long? OpenBlackoutStartMicroseconds => null;
    void SetBlackout(bool enabled);
}
