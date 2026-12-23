using OpenCap.Storage.Meetings;
using OpenCap.Core.Meetings;
using OpenCap.Media;
using System.Diagnostics;
using System.Text;

namespace OpenCap.Speech;

public sealed record FileTranscriptionPreview(FileTranscriptionResult Result, IReadOnlyList<FileSpeechSegment> Segments,
    MediaFingerprint? Fingerprint = null, long? StartedUnixMs = null, long? FinishedUnixMs = null,
    IncompleteAudioEvidenceReference? IncompleteAudioEvidence = null, bool StrictTimelineVerified = false);
public enum FileTranscriptionStage { VerifyBefore, LoadModel, Transcribing, VerifyTimeline, VerifyAfter }
/// <summary>Hash stages report bytes; transcription reports 16 kHz samples and an optional estimated total.</summary>
public sealed record FileTranscriptionProgress(FileTranscriptionStage Stage, long Current, long? Total);

public interface IFileTranscriptionPreviewService
{
    Task<FileTranscriptionPreview> TranscribeAsync(string path, string modelDirectory, int? streamIndex,
        IProgress<FileSpeechSegment> progress, CancellationToken cancellationToken);
    Task<FileTranscriptionPreview> TranscribeWithProgressAsync(string path, string modelDirectory, int? streamIndex,
        IProgress<FileSpeechSegment> progress, IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => TranscribeAsync(path, modelDirectory, streamIndex, progress, cancellationToken);
    Task<FileTranscriptionPreview> TranscribeConfiguredAsync(string path, string modelDirectory, int? streamIndex,
        OfflineTranscriptionOptions options, IProgress<FileSpeechSegment> progress,
        IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => options is { Language: "auto", PunctuationRequested: false, ExpectedModelId: null }
            ? TranscribeWithProgressAsync(path, modelDirectory, streamIndex, progress, workProgress, cancellationToken)
            : throw new InvalidOperationException("当前预览服务不支持所选文件识别配置。");
    Task<FileTranscriptionPreview> TranscribeOnlineAsync(string path, InstalledOnlineModel model, int? streamIndex,
        OnlineFileTranscriptionOptions options, IProgress<FileSpeechSegment> progress,
        IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => Task.FromException<FileTranscriptionPreview>(new NotSupportedException("当前预览服务不支持 Zipformer 文件识别。"));
}

/// <summary>Runs the local preview off the UI thread and verifies the opened file's identity afterward.</summary>
public sealed class FileTranscriptionPreviewService(IOfflineFileTranscriber? transcriber = null, IOnlineFileTranscriber? onlineTranscriber = null)
    : IFileTranscriptionPreviewService
{
    private const int MaxPreviewSegments = 50_000;
    private const int MaxPreviewTextBytes = 32 * 1024 * 1024;
    private readonly IOfflineFileTranscriber _transcriber = transcriber ?? new OfflineFileTranscriberService();
    private readonly IOnlineFileTranscriber _onlineTranscriber = onlineTranscriber ?? new OnlineFileTranscriberService();

    public Task<FileTranscriptionPreview> TranscribeAsync(string path, string modelDirectory, int? streamIndex,
        IProgress<FileSpeechSegment> progress, CancellationToken cancellationToken)
        => TranscribeWithProgressAsync(path, modelDirectory, streamIndex, progress, null, cancellationToken);

    public Task<FileTranscriptionPreview> TranscribeWithProgressAsync(string path, string modelDirectory, int? streamIndex,
        IProgress<FileSpeechSegment> progress, IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => TranscribeConfiguredAsync(path, modelDirectory, streamIndex, new OfflineTranscriptionOptions(), progress, workProgress, cancellationToken);

    public Task<FileTranscriptionPreview> TranscribeConfiguredAsync(string path, string modelDirectory, int? streamIndex,
        OfflineTranscriptionOptions options, IProgress<FileSpeechSegment> progress,
        IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => TranscribeCoreAsync(path, progress, workProgress,
            (stream, accept, report, token) => _transcriber.TranscribeConfigured(stream, streamIndex, modelDirectory, options, accept, report, token), cancellationToken);

    public Task<FileTranscriptionPreview> TranscribeOnlineAsync(string path, InstalledOnlineModel model, int? streamIndex,
        OnlineFileTranscriptionOptions options, IProgress<FileSpeechSegment> progress,
        IProgress<FileTranscriptionProgress>? workProgress, CancellationToken cancellationToken)
        => TranscribeCoreAsync(path, progress, workProgress,
            (stream, accept, report, token) => _onlineTranscriber.Transcribe(stream, streamIndex, model, options, accept, report, token), cancellationToken);

    private static Task<FileTranscriptionPreview> TranscribeCoreAsync(string path,
        IProgress<FileSpeechSegment> progress, IProgress<FileTranscriptionProgress>? workProgress,
        Func<Stream, Action<FileSpeechSegment>, Action<DecodedAudioProgress>, CancellationToken, FileTranscriptionResult> transcribe,
        CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(path);
            var reporter = new WorkProgressReporter(workProgress);
            MediaFingerprint before = source.Fingerprint(cancellationToken,
                (current, total) => reporter.Report(FileTranscriptionStage.VerifyBefore, current, total));
            IncompleteAudioEvidenceReference? incomplete = AudioFragmentEvidenceStore.InspectReference(path, before, cancellationToken);
            var segments = new List<FileSpeechSegment>();
            long textBytes = 0;
            reporter.Report(FileTranscriptionStage.LoadModel, 0, null);
            FileTranscriptionResult result = transcribe(source.Stream, segment =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (segments.Count >= MaxPreviewSegments) throw new InvalidDataException("预览句段过多，已停止识别。");
                if (segment.Text.Length > 100_000) throw new InvalidDataException("单个识别句段超过长度限制。");
                textBytes = checked(textBytes + Encoding.UTF8.GetByteCount(segment.Text));
                if (textBytes > MaxPreviewTextBytes) throw new InvalidDataException("识别文字超过大小限制，已停止预览。");
                segments.Add(segment);
                progress.Report(segment);
            }, decoded => reporter.Report(FileTranscriptionStage.Transcribing, decoded.ProcessedSamples, decoded.EstimatedTotalSamples), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            bool strictTimelineVerified = false;
            if (result.Audio.ContainerOriginKnown && result.Audio.Discontinuities == 0 && incomplete is null)
            {
                // Independently decode the exact same opened media with strict PTS.
                // Recognition retains the legacy mapping; only a matching strict
                // proof makes that mapping eligible for synchronized subtitles.
                reporter.Report(FileTranscriptionStage.VerifyTimeline, 0, null);
                try
                {
                    source.Stream.Position = 0;
                    long? firstSample = null, nextSample = null;
                    DecodedAudioInfo strict = FfmpegAudioDecoder.DecodeStrict(source.Stream, result.Audio.StreamIndex, block =>
                    {
                        try
                        {
                            if (!block.TimelineAnchored || block.Generation != 0 || block.StartSample < 0
                                || nextSample.HasValue && block.StartSample != nextSample.Value)
                                throw new InvalidDataException("音频时间戳不连续或未锚定。");
                            firstSample ??= block.StartSample;
                            nextSample = checked(block.StartSample + block.Samples.LongLength);
                        }
                        finally { Array.Clear(block.Samples); }
                    }, cancellationToken, decoded => reporter.Report(FileTranscriptionStage.VerifyTimeline,
                        decoded.ProcessedSamples, decoded.EstimatedTotalSamples));
                    strictTimelineVerified = strict.SampleCount > 0 && strict.SampleCount == result.Audio.SampleCount
                        && strict.StreamIndex == result.Audio.StreamIndex && strict.InputSampleRate == result.Audio.InputSampleRate
                        && strict.InputChannels == result.Audio.InputChannels && strict.ContainerOriginKnown && strict.Discontinuities == 0
                        && strict.TimestampsComplete && strict.LegacyTimelineCompatible
                        && strict.TimelinePolicy == FfmpegAudioDecoder.StrictTimelinePolicy && strict.TimestampQuantumSamples is >= 1 and <= 16
                        && firstSample.HasValue && nextSample.HasValue
                        && segments.All(segment => segment.StartSample >= firstSample.Value && segment.EndSample <= nextSample.Value);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                    or NotSupportedException or OverflowException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    // The recognized text remains available; no synchronized SRT
                    // can be produced without the independent proof.
                    strictTimelineVerified = false;
                }
            }
            MediaFingerprint after = source.Fingerprint(cancellationToken,
                (current, total) => reporter.Report(FileTranscriptionStage.VerifyAfter, current, total));
            if (before != after) throw new IOException("媒体内容在识别期间发生变化，预览已丢弃。");
            if (incomplete != AudioFragmentEvidenceStore.InspectReference(path, after, cancellationToken))
                throw new IOException("录音不完整证据在识别期间发生变化，预览已丢弃。");
            long finished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return new FileTranscriptionPreview(result, segments, before, started, finished, incomplete, strictTimelineVerified);
        }, cancellationToken);

    private sealed class WorkProgressReporter(IProgress<FileTranscriptionProgress>? target)
    {
        private long _lastReport;
        private FileTranscriptionStage? _lastStage;
        public void Report(FileTranscriptionStage stage, long current, long? total)
        {
            if (target is null) return;
            bool changed = _lastStage != stage;
            bool finished = total is { } expected && expected > 0 && current >= expected
                && stage is (FileTranscriptionStage.VerifyBefore or FileTranscriptionStage.VerifyAfter);
            if (!changed && !finished && Stopwatch.GetElapsedTime(_lastReport) < TimeSpan.FromMilliseconds(250)) return;
            _lastStage = stage;
            _lastReport = Stopwatch.GetTimestamp();
            target.Report(new FileTranscriptionProgress(stage, current, total));
        }
    }
}
