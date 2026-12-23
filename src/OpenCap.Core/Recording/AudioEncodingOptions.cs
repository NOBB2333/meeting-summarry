namespace OpenCap.Core.Recording;

/// <summary>Immutable AAC output settings, fixed for an individual capture session.</summary>
public sealed record AudioEncodingOptions
{
    public static AudioEncodingOptions Default { get; } = new(2, 96);
    public int Channels { get; }
    public int BitRateKbps { get; }

    public AudioEncodingOptions(int channels, int bitRateKbps)
    {
        if (channels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channels));
        if (bitRateKbps is < 16 or > 320) throw new ArgumentOutOfRangeException(nameof(bitRateKbps));
        Channels = channels;
        BitRateKbps = bitRateKbps;
    }
}

/// <summary>Controls the encoding of subsequent sessions; active sessions keep their own snapshot.</summary>
public interface IAudioEncodingControl { AudioEncodingOptions AudioEncoding { get; set; } }

/// <summary>Exposes the settings actually captured by a session, for combined recordings.</summary>
public interface IAudioEncodingSession { AudioEncodingOptions AudioEncoding { get; } }

public sealed class AudioEncodingState
{
    private AudioEncodingOptions _value = AudioEncodingOptions.Default;
    public AudioEncodingOptions Value
    {
        get => Volatile.Read(ref _value);
        set { ArgumentNullException.ThrowIfNull(value); Volatile.Write(ref _value, value); }
    }
}
