using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

/// <summary>Metadata for one packed, opaque BGRA preview. The timestamp uses the recording's pause-adjusted clock.</summary>
public readonly record struct ScreenPreviewInfo(int Width, int Height, int Stride, long TimestampMicroseconds);

/// <summary>
/// Cumulative counters and CPU-side elapsed times, expressed in Stopwatch ticks. Encoder time
/// includes conversion and submission; it does not measure hardware completion or GPU usage.
/// </summary>
public readonly record struct ScreenFrameMetrics(long CapturedFrames, long EncodedFrames, long SourceDroppedFrames,
    long QueueDroppedFrames, int PendingFrames, int PeakPendingFrames, long CopiedFrames, long CopiedBytes,
    long CaptureCopyTicks, long DequeuedFrames, long QueueWaitTicks, long PreviewFrames, long PreviewTicks,
    long EncoderSubmissions, long EncoderTicks, long FragmentConfirmedThroughMicroseconds,
    long StopwatchFrequency, bool IdenticalFrameCoalescingAvailable, long ContentComparisons,
    long IdenticalFrames, long ComparisonBypassedFrames, long ContentComparisonTicks);

/// <summary>Optional video preview and diagnostics on a recording session.</summary>
public interface IScreenFrameTelemetry
{
    /// <summary>Consumers enable preview only while visible. Disabling discards the pending preview.</summary>
    bool PreviewEnabled { get; set; }

    /// <summary>Copies and consumes the latest preview into caller-owned memory; at most 640×360×4 bytes are needed.</summary>
    bool TryCopyPreview(Span<byte> destination, out ScreenPreviewInfo info);

    ScreenFrameMetrics GetFrameMetrics();
}

/// <summary>Read-only bounded screen preview session used before recording starts.</summary>
public interface IScreenPreviewSession : IDisposable
{
    string? Error { get; }
    bool TryCopyPreview(Span<byte> destination, out ScreenPreviewInfo info);
}

public interface IScreenPreviewRecorder
{
    IScreenPreviewSession StartPreview(string targetId, ScreenRecordingRegion? region = null);
}

/// <summary>Frame counters for one independent capture segment, with completion and encoder evidence.</summary>
public sealed record ScreenFrameSegmentDiagnostics(int SegmentNumber, bool Completed, bool? Saved,
    string? EncoderName, bool? HardwareEncoding, bool? EncoderFellBack, ScreenFrameMetrics? Metrics,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoEncodingEvidence? Encoding = null);

/// <summary>Only available video telemetry; gaps between independent segments are not estimated.</summary>
public sealed record ScreenFrameDiagnostics(ScreenFrameSegmentDiagnostics[] Segments, bool Truncated);

public interface IScreenFrameDiagnostics
{
    ScreenFrameDiagnostics GetFrameDiagnostics();
}

/// <summary>
/// Process-wide samples. CPU is the percentage of one logical CPU since the previous sample and may exceed
/// 100. Managed allocation and GC pause values are cumulative since sampling began, not just recording work.
/// Null means the platform did not provide a reliable measurement.
/// </summary>
public sealed record RecordingProcessSample(long ElapsedMilliseconds, double? CpuPercent,
    long? WorkingSetBytes, long? PrivateBytes, long? ManagedAllocatedBytesSinceStart,
    long? GcPauseMicrosecondsSinceStart, int? Gen0CollectionsSinceStart,
    int? Gen1CollectionsSinceStart, int? Gen2CollectionsSinceStart);

/// <summary>Raw, bounded process samples; elapsed time includes periods when recording was paused.</summary>
public sealed record RecordingProcessDiagnostics(int SamplingIntervalMilliseconds, bool Completed, bool Truncated,
    bool SamplingInterrupted, RecordingProcessSample[] Samples)
{
    public const int MaximumSampleCount = 4096;
}

/// <summary>Privacy-limited snapshot; excludes meeting text, media paths and audio samples.</summary>
public sealed record RecordingDiagnosticsReport(int SchemaVersion, long CapturedUnixMs, string ApplicationFlavor,
    string OperatingSystem, string ProcessArchitecture, string Runtime, string MeasurementScope, int RequestedFramesPerSecond,
    bool Finished, bool? Saved, bool? RequiresApplicationRestart, ScreenFrameDiagnostics Video,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingProcessDiagnostics? Process = null);
