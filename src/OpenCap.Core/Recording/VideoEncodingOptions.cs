using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

[JsonConverter(typeof(JsonStringEnumConverter<VideoCodecPreference>))]
public enum VideoCodecPreference { H264, Hevc, Av1, Automatic }

/// <summary>Video settings captured at the beginning of an individual recording segment.</summary>
public sealed record VideoEncodingOptions
{
    public static VideoEncodingOptions Default { get; } = new();
    public int? Quality { get; }
    public int? MaxBitRateKbps { get; }
    public int? GopSeconds { get; }
    public bool FastSoftware { get; }
    public bool Adaptive { get; }
    public VideoCodecPreference Codec { get; }
    public bool PreferH264 { get; }
    public string? EncoderName { get; }

    public VideoEncodingOptions(int? quality = null, int? maxBitRateKbps = null, int? gopSeconds = null,
        bool fastSoftware = false, bool adaptive = true, VideoCodecPreference codec = VideoCodecPreference.H264,
        bool preferH264 = false, string? encoderName = null)
    {
        if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
        if (encoderName is not null && (!IsKnownEncoder(encoderName) || codec != VideoCodecPreference.Automatic && EncoderCodec(encoderName) != codec))
            throw new ArgumentException("指定的视频编码器不受支持，或与视频格式不一致。", nameof(encoderName));
        if (quality is < 1 or > 51) throw new ArgumentOutOfRangeException(nameof(quality));
        if (maxBitRateKbps is < 100 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maxBitRateKbps));
        if (gopSeconds is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(gopSeconds));
        (Quality, MaxBitRateKbps, GopSeconds, FastSoftware, Adaptive, Codec, PreferH264, EncoderName) =
            (quality, maxBitRateKbps, gopSeconds, fastSoftware, adaptive, codec, preferH264, encoderName);
    }

    public static bool IsKnownEncoder(string name) => name is "libx264" or "libx265" or "libsvtav1"
        or "h264_videotoolbox" or "hevc_videotoolbox" or "h264_qsv" or "hevc_qsv" or "av1_qsv"
        or "h264_nvenc" or "hevc_nvenc" or "av1_nvenc" or "h264_amf" or "hevc_amf" or "av1_amf";

    private static VideoCodecPreference EncoderCodec(string name) => name.StartsWith("hevc_", StringComparison.Ordinal) || name == "libx265"
        ? VideoCodecPreference.Hevc : name.StartsWith("av1_", StringComparison.Ordinal) || name == "libsvtav1"
            ? VideoCodecPreference.Av1 : VideoCodecPreference.H264;
}

/// <summary>Controls subsequent screen segments; an active encoder retains its original snapshot.</summary>
public interface IVideoEncodingControl { VideoEncodingOptions VideoEncoding { get; set; } }

public sealed class VideoEncodingState
{
    private VideoEncodingOptions _value = VideoEncodingOptions.Default;
    public VideoEncodingOptions Value
    {
        get => Volatile.Read(ref _value);
        set { ArgumentNullException.ThrowIfNull(value); Volatile.Write(ref _value, value); }
    }
}

/// <summary>Encoder context values reported after opening; quality and bitrate remain encoder-dependent.</summary>
public sealed record VideoEncodingEvidence(string EncoderName, bool Hardware, bool FellBack,
    int Width, int Height, int NominalFramesPerSecond, VideoEncodingOptions Requested,
    long ReportedMaxBitRate, int ReportedGopSize);

public interface IVideoEncodingSession { VideoEncodingEvidence? EncodingEvidence { get; } }
