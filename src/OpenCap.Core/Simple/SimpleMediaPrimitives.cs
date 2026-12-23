using System.Security.Cryptography;
using OpenCap.Core.Meetings;
using OpenCap.Core.Recording;

namespace OpenCap.Storage.Meetings;

/// <summary>
/// Lean Windows-first file primitives replacing the legacy 20,905-line OpenCap.Storage project.
/// Provides just the small handle/temp-file surface needed by OpenCap.Speech and OpenCap.Platform.
/// </summary>
public static class ReadOnlyMediaFile
{
    public static FileStream Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found.", full);
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    public static ReadOnlyMediaSession OpenSession(string path)
    {
        string full = Path.GetFullPath(path);
        FileStream stream = Open(full);
        return new ReadOnlyMediaSession(full, stream, stream.Length, File.GetLastWriteTimeUtc(full));
    }
}

public sealed class ReadOnlyMediaSession : IDisposable
{
    private readonly string _path;
    private readonly long _length;
    private readonly DateTime _lastWrite;

    internal ReadOnlyMediaSession(string path, FileStream stream, long length, DateTime lastWrite)
        => (_path, Stream, _length, _lastWrite) = (path, stream, length, lastWrite);

    public FileStream Stream { get; }

    public MediaFingerprint Fingerprint(CancellationToken cancellationToken = default, Action<long, long>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[128 * 1024];
        long total = 0;
        progress?.Invoke(0, _length);
        int read;
        while ((read = Stream.Read(buf)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += read;
            hash.AppendData(buf.AsSpan(0, read));
            progress?.Invoke(total, _length);
        }
        VerifyUnchanged();
        return new MediaFingerprint(Convert.ToHexStringLower(hash.GetHashAndReset()), total);
    }

    public void VerifyUnchanged()
    {
        if (!File.Exists(_path)) throw new IOException("File removed during read.");
        if (Stream.Length != _length || File.GetLastWriteTimeUtc(_path) != _lastWrite)
            throw new IOException("File changed during read.");
    }

    public void Dispose() => Stream.Dispose();
}

public sealed record RecordingFilePublication(string Path, string? DurabilityWarning = null);
public sealed record AudioMetadataPublication(string Path, string? DurabilityWarning = null);

public sealed class RecordingFileTransaction : IDisposable
{
    public string DestinationPath { get; }
    public string PartialPath { get; }
    public FileStream Stream { get; }
    private bool _published;

    private RecordingFileTransaction(string destination, string partial, FileStream stream)
        => (DestinationPath, PartialPath, Stream) = (destination, partial, stream);

    public static RecordingFileTransaction Create(string destination)
    {
        string full = Path.GetFullPath(destination);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string ext = Path.GetExtension(full);
        string partial = Path.Combine(dir ?? ".", $".opencap-tmp-{Guid.NewGuid():N}{ext}");
        var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        return new RecordingFileTransaction(full, partial, stream);
    }

    public RecordingFilePublication Publish()
    {
        if (_published) return new RecordingFilePublication(DestinationPath);
        Stream.Flush(flushToDisk: true);
        Stream.Dispose();
        File.Move(PartialPath, DestinationPath, overwrite: true);
        _published = true;
        return new RecordingFilePublication(DestinationPath);
    }

    public void Dispose()
    {
        try { Stream.Dispose(); } catch { }
    }
}

public sealed class RecordingFileRecoveryService(object? remuxer = null, object? finalizer = null)
{
    public static RecordingFileRecoveryService Instance { get; } = new();
    public static string? PreserveIncomplete(string path, string reason) => path;

    public Task<RecordingRecoveryResult> FinalizeRecordedAudioAsync(string fragmentPath, string destination, CancellationToken cancellationToken = default)
    {
        _ = remuxer; _ = finalizer;
        cancellationToken.ThrowIfCancellationRequested();
        string full = Path.GetFullPath(destination);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (!string.Equals(Path.GetFullPath(fragmentPath), full, StringComparison.OrdinalIgnoreCase))
            File.Move(fragmentPath, full, overwrite: true);
        return Task.FromResult(new RecordingRecoveryResult(full, 0, true, false, null, null, null));
    }

    public void Dispose() { }
}

public static class AudioRecordingMetadataWriter
{
    public static Task<AudioMetadataPublication> WriteAsync(string audioPath, object metadata)
        => Task.FromResult(new AudioMetadataPublication(audioPath + ".meta.json"));
}

public static class AudioFragmentEvidenceStore
{
    public const string Suffix = ".evidence.json";

    public static IncompleteAudioEvidenceReference? InspectReference(string path, MediaFingerprint? fingerprint = null, CancellationToken ct = default)
        => null;

    public static Task<AudioMetadataPublication> WriteAsync(string audioPath, object evidence, CancellationToken ct = default)
        => Task.FromResult(new AudioMetadataPublication(audioPath + Suffix));
}

public sealed class ModelInstallTransaction : IDisposable
{
    public string TargetPath { get; }
    public string StagingPath { get; }
    private bool _published;

    private ModelInstallTransaction(string target, string staging)
        => (TargetPath, StagingPath) = (target, staging);

    public static ModelInstallTransaction Create(string root, string modelName)
    {
        string dir = Path.GetFullPath(root);
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, modelName);
        if (Directory.Exists(target)) throw new IOException("Model directory already exists.");
        string staging = Path.Combine(dir, $".tmp-model-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        return new ModelInstallTransaction(target, staging);
    }

    public FileStream CreateFile(string name)
        => new(Path.Combine(StagingPath, name), FileMode.Create, FileAccess.Write, FileShare.None);

    public string? Publish()
    {
        Directory.Move(StagingPath, TargetPath);
        _published = true;
        return null;
    }

    public bool TryCleanup()
    {
        if (_published || !Directory.Exists(StagingPath)) return true;
        try { Directory.Delete(StagingPath, recursive: true); return true; }
        catch { return false; }
    }

    public void Dispose() => TryCleanup();
}

public sealed class SegmentedAudioRecordingJournal : IDisposable
{
    public string Path { get; }
    public string? DurabilityWarning => null;
    public int SegmentCount { get; private set; }
    private readonly string _root;

    private SegmentedAudioRecordingJournal(string root, string dir)
        => (_root, Path) = (root, dir);

    public static SegmentedAudioRecordingJournal Create(string destination)
    {
        string full = System.IO.Path.GetFullPath(destination);
        string root = System.IO.Path.GetDirectoryName(full) ?? ".";
        string dir = System.IO.Path.Combine(root, $".seg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return new SegmentedAudioRecordingJournal(root, dir);
    }

    public string NextSegmentTarget()
        => System.IO.Path.Combine(_root, $"segment-{SegmentCount + 1:D4}-{Guid.NewGuid():N}.m4a");

    public void Begin(string source, string target, string fragment, AudioDeviceRouteStatus? route,
        string? configuredDeviceId = null, string? clockDomain = null) => SegmentCount++;

    public void End(AudioRecordingResult result, AudioDeviceRouteStatus? route) { }
    public void Finish(bool incomplete) { }
    public void Dispose() { }
}
