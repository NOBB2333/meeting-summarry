using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Meetings;

namespace OpenCap.Media;

public sealed class FfmpegAudioStreamReader : IMediaAudioStreamReader
{
    public AudioStreamInspection Inspect(Stream source, CancellationToken cancellationToken = default)
        => FfmpegAudioStreamInspector.Inspect(source, cancellationToken);
}

/// <summary>Inspects an already-open stream without proving the player's selected track.</summary>
public static unsafe class FfmpegAudioStreamInspector
{
    public static AudioStreamInspection Inspect(Stream source, CancellationToken cancellationToken = default)
    {
        using var input = FfmpegInput.Open(source, cancellationToken);
        AVFormatContext* format = input.Format;
        var streams = new List<AudioStreamDescription>();
        for (uint i = 0; i < format->nb_streams; i++)
        {
            AVStream* stream = format->streams[i];
            if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO) continue;
            AVCodecParameters* parameters = stream->codecpar;
            streams.Add(new AudioStreamDescription(stream->index, ffmpeg.avcodec_get_name(parameters->codec_id),
                parameters->sample_rate, parameters->ch_layout.nb_channels,
                (stream->disposition & ffmpeg.AV_DISPOSITION_DEFAULT) != 0));
        }
        int best = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
        input.ThrowIfFailed();
        return new AudioStreamInspection(streams, best >= 0 ? best : null);
    }
}
