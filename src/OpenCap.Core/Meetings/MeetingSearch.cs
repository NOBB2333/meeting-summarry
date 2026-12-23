namespace OpenCap.Core.Meetings;

public sealed record MeetingIndexUpdate(int Indexed, int Unchanged, int Unavailable, IReadOnlyList<string> Issues);

public sealed record MeetingSearchHit(
    string BasePath,
    string Title,
    string Field,
    string Text,
    ulong? SegmentId,
    ulong? StartMs,
    ulong? EndMs,
    bool Available,
    bool Stale,
    bool? MediaAvailable = null,
    string? MatchKind = null,
    string? SourceFingerprint = null,
    ulong? SegmentRevision = null);

// Total counts meetings. A page can contain several source hits per meeting.
public sealed record MeetingSearchPage(int Total, IReadOnlyList<MeetingSearchHit> Hits, bool HasMoreHits = false,
    string? Notice = null);
public sealed record KnownMeetingEntry(string BasePath, string Title, long? RecordingStartedUnixMs, long? ModifiedUnixMs, bool Stale,
    string? SourceFingerprint = null);
public sealed record KnownMeetingList(IReadOnlyList<KnownMeetingEntry> Meetings, IReadOnlyList<string> Issues);

/// <summary>Lists cached meeting identities without treating the index as an authoritative meeting file.</summary>
public interface IKnownMeetingIndex
{
    Task<KnownMeetingList> ReadKnownMeetingsAsync(string root, CancellationToken cancellationToken = default);
}

public sealed record SemanticIndexUpdate(int Meetings, int Created, int Reused, int Unchanged,
    int Unavailable, IReadOnlyList<string> Issues);

/// <summary>Optional, explicitly initiated local text-embedding index; meeting files remain authoritative.</summary>
public interface ISemanticMeetingSearchIndex
{
    Task<SemanticIndexUpdate> BuildSemanticAsync(string root, string model, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
    Task<int> ClearSemanticAsync(string root, CancellationToken cancellationToken = default);
    Task<MeetingSearchPage> SearchHybridAsync(string root, string query, MeetingSearchFilter filter, string model,
        int page = 0, int pageSize = 50, CancellationToken cancellationToken = default);
}
public sealed record MeetingSearchFilter(string? Field = null, string? Title = null,
    long? ModifiedFromUnixMs = null, long? ModifiedBeforeUnixMs = null,
    bool DateByRecording = false, long? MinDurationMs = null, long? MaxDurationMs = null,
    string? Source = null, string? Status = null, string? Tag = null, string? Speaker = null)
{
    public bool IsEmpty => Field is null && string.IsNullOrWhiteSpace(Title)
        && ModifiedFromUnixMs is null && ModifiedBeforeUnixMs is null
        && MinDurationMs is null && MaxDurationMs is null && Source is null && Status is null
        && string.IsNullOrWhiteSpace(Tag) && string.IsNullOrWhiteSpace(Speaker);
}

public interface IMeetingSearchIndex
{
    Task<MeetingIndexUpdate> SynchronizeAsync(string root, CancellationToken cancellationToken = default);
    Task<MeetingSearchPage> SearchAsync(string root, string query, int page = 0, int pageSize = 50,
        CancellationToken cancellationToken = default);
    Task<MeetingSearchPage> SearchFilteredAsync(string root, string query, MeetingSearchFilter filter, int page = 0, int pageSize = 50,
        CancellationToken cancellationToken = default);
}

/// <summary>Refresh only known changed meeting base paths; a full scan is still needed after watcher errors.</summary>
public interface IMeetingIncrementalSearchIndex
{
    Task<MeetingIndexUpdate> SynchronizePathsAsync(string root, IReadOnlyCollection<string> basePaths,
        CancellationToken cancellationToken = default);
}

/// <summary>Moves a rebuildable search record after a journalled meeting rename.</summary>
public interface IMeetingIndexRelocator
{
    Task RelocateAsync(string root, string oldBasePath, string newBasePath, string meetingId,
        CancellationToken cancellationToken = default);
}
