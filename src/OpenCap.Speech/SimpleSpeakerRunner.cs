using System.Diagnostics;
using OpenCap.Core.Meetings;
using OpenCap.Core.Simple;
using OpenCap.Media;

namespace OpenCap.Speech;

/// <summary>
/// Clean, direct offline speaker diarization runner for OpenCap 5.
/// Decodes any media file to 16 kHz mono f32le via FFmpeg CLI and runs local Sherpa-ONNX pyannote + CAM++/ERes2Net.
/// </summary>
public static class SimpleSpeakerRunner
{
    public sealed record SpeakerSegmentTurn(long StartMs, long EndMs, uint SpeakerId);

    public static Task<List<SpeakerSegmentTurn>> RunAsync(
        string mediaPath,
        InstalledSpeakerModels models,
        int speakerCount = 0,
        float threshold = 0.55f,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => Run(mediaPath, models, speakerCount, threshold, progress, cancellationToken), cancellationToken);

    private static List<SpeakerSegmentTurn> Run(
        string mediaPath,
        InstalledSpeakerModels models,
        int speakerCount,
        float threshold,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("找不到媒体文件。", mediaPath);
        string ffmpeg = FfmpegCli.FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频进行说话人分析。");
        string segPath = Path.Combine(models.Directory, "model.int8.onnx");
        string embPath = Path.Combine(models.Directory, models.EmbeddingFileName);
        if (!File.Exists(segPath) || !File.Exists(embPath))
            throw new FileNotFoundException("说话人模型文件不完整，请在「设置与模型」重新下载。");

        progress?.Report("正在使用 FFmpeg 解码为 16 kHz 单声道…");
        float[] samples = DecodeMono16k(ffmpeg, mediaPath, ct);
        if (samples.Length < 1600)
            throw new InvalidDataException("音频过短，无法分析说话人。");

        progress?.Report($"本地 CPU 正在分析说话人（音频 {samples.Length / 960_000.0:F1} 分钟）…");
        int threads = Math.Clamp(Environment.ProcessorCount, 1, 4);
        using var diarizer = new NativeOfflineSpeakerDiarizer(segPath, embPath, threads, Math.Clamp(speakerCount, 0, 20), Math.Clamp(threshold, 0.1f, 1f));
        SpeakerTurn[] turns = diarizer.Process(samples, ct);

        return turns.Select(t => new SpeakerSegmentTurn((long)t.StartMs, (long)t.EndMs, t.Speaker)).ToList();
    }

    /// <summary>Assigns each transcript segment the speaker with maximum temporal overlap.</summary>
    public static void ApplyToSegments(IList<SimpleSegment> segments, IReadOnlyList<SpeakerSegmentTurn> turns)
    {
        foreach (SimpleSegment seg in segments)
        {
            long sStart = seg.StartMs;
            long sEnd = seg.EndMs > seg.StartMs ? seg.EndMs : seg.StartMs + 2000;
            var overlap = new Dictionary<uint, long>();
            foreach (SpeakerSegmentTurn t in turns)
            {
                if (t.EndMs <= sStart) continue;
                if (t.StartMs >= sEnd) break;
                long dur = Math.Min(sEnd, t.EndMs) - Math.Max(sStart, t.StartMs);
                if (dur > 0) overlap[t.SpeakerId] = overlap.GetValueOrDefault(t.SpeakerId) + dur;
            }
            if (overlap.Count > 0)
            {
                uint best = overlap.MaxBy(kv => kv.Value).Key;
                seg.Speaker = $"说话人 {best}";
            }
        }
    }

    private static float[] DecodeMono16k(string ffmpeg, string path, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in new[] { "-v", "error", "-i", path, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "pipe:1" })
            proc.StartInfo.ArgumentList.Add(a);
        proc.Start();

        using var ms = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        ct.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg 解码失败：{err}");

        byte[] raw = ms.ToArray();
        int count = raw.Length / 4;
        float[] samples = new float[count];
        Buffer.BlockCopy(raw, 0, samples, 0, count * 4);
        return samples;
    }
}
