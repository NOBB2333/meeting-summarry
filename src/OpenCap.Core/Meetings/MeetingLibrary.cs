namespace OpenCap.Core.Meetings;

public sealed record MeetingSnapshot(
    string BasePath,
    MeetingManifest? Manifest,
    MeetingMetadata? Metadata,
    Transcript? Transcript,
    IReadOnlyList<string> Issues)
{
    public string Title => !string.IsNullOrWhiteSpace(Metadata?.Title) ? Metadata.Title
        : !string.IsNullOrWhiteSpace(Manifest?.Title) ? Manifest.Title : Path.GetFileName(BasePath);
    public string? MeetingId => Manifest?.MeetingId;
    // Display metadata only; meeting files remain authoritative and may change after discovery.
    public MeetingLibraryTime? LibraryTime { get; init; }
    // An unavailable entry is a read-only search-index snapshot, not a live meeting file.
    public bool IsUnavailable { get; init; }
}

public sealed record MeetingLibraryTime(long? RecordingStartedUnixMs, long? ModifiedUnixMs);

public sealed record MeetingDiscovery(IReadOnlyList<MeetingSnapshot> Meetings, IReadOnlyList<string> Issues);
public sealed record MeetingPathDiscovery(IReadOnlyList<string> BasePaths, IReadOnlyList<string> Issues);

public interface IMeetingRepository
{
    Task<MeetingPathDiscovery> DiscoverPathsAsync(string root, CancellationToken cancellationToken = default);
    Task<MeetingDiscovery> DiscoverAsync(string root, CancellationToken cancellationToken = default);
    Task<MeetingSnapshot> ReadAsync(string basePath, CancellationToken cancellationToken = default);
}
