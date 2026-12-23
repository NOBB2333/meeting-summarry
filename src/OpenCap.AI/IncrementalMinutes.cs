using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCap.Core.Meetings;

namespace OpenCap.AI;

/// <summary>One confirmed segment and its attribution at a particular revision. Times are segment estimates.</summary>
public sealed record LiveMinutesSource(ulong Id, ulong Revision, ulong StartMs, ulong EndMs, string Text,
    string SpeakerRevision, string SpeakerLabel, bool Stable = true);

public sealed record LiveMinutesRequest(string RequestId, ulong Generation, ulong DocumentRevision,
    IReadOnlyList<LiveMinutesSource> Sources, IReadOnlyList<LiveMinutesSource> Changed,
    IReadOnlyList<MeetingLiveNoteItem> ExistingItems, bool FinalStage, bool InputComplete,
    bool InputCancelled, IReadOnlyList<ulong[]> InputGaps);

/// <summary>
/// Keeps the user's document authoritative. The model may propose edits only to selected unlocked
/// items; every proposed fact must cite an unchanged confirmed source. New arrivals do not invalidate
/// an in-flight request unless a source actually used by that request changed.
/// </summary>
public sealed class IncrementalMinutes
{
    private const int MaximumSources = 50_000, MaximumItems = 10_000, MaximumText = 20_000;
    public const int MaximumSourceCharacters = 4_000_000;
    private const int MaximumItemCharacters = 4_000_000, MaximumEvidence = 100_000;
    private const string FingerprintsKey = "coverage_fingerprints_v1";
    private const string ProgressKey = "final_review_progress_v1";
    private static readonly string EmptySpeaker = "segment-v1:" + Convert.ToHexStringLower(SHA256.HashData("[]"u8));
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "topic", "point", "decision", "action", "risk", "unresolved" };
    private readonly object _gate = new();
    private readonly Dictionary<ulong, LiveMinutesSource> _sources = [];
    private readonly Dictionary<ulong, string> _fingerprints = [];
    private readonly Dictionary<ulong, string> _currentFingerprints = [];
    private readonly Dictionary<ulong, List<MeetingLiveNoteItem>> _evidenceIndex = [];
    private readonly HashSet<string> _finalReviewed = new(StringComparer.Ordinal);
    private MeetingLiveNotes _notes;
    private string? _activeRequest;
    private bool _finalStarted;
    private int _sourceCharacters;

    private bool _restoring;
    public IncrementalMinutes(string meetingId, string runId, MeetingLiveNotes? existing = null, IEnumerable<LiveMinutesSource>? sources = null)
    {
        if (string.IsNullOrWhiteSpace(meetingId) || string.IsNullOrWhiteSpace(runId))
            throw new ArgumentException("实时纪要需要会议和转写运行身份。");
        _notes = existing is null ? new MeetingLiveNotes { SchemaVersion = 1, MeetingId = meetingId, RunId = runId } : Clone(existing);
        if (_notes.SchemaVersion != 1 || _notes.MeetingId != meetingId || _notes.RunId != runId
            || _notes.Revision == ulong.MaxValue || _notes.RequestGeneration == ulong.MaxValue
            || _notes.Items is null || _notes.Coverage is null || _notes.Items.Count > MaximumItems
            || _notes.Items.Any(item => item is null || item.Evidence is null || item.Evidence.Any(evidence => evidence is null)
                || item.Text is null || item.Kind is null || item.Status is null || string.IsNullOrWhiteSpace(item.ItemId))
            || _notes.Items.Select(item => item.ItemId).Distinct(StringComparer.Ordinal).Count() != _notes.Items.Count)
            throw new InvalidDataException("实时纪要身份或结构无效，原文未更改。");
        ValidateItems(_notes.Items);
        RebuildEvidenceIndex();
        if (_notes.Extra?.TryGetValue(FingerprintsKey, out JsonElement hashes) == true)
        {
            if (hashes.ValueKind != JsonValueKind.Object) throw new InvalidDataException("实时纪要覆盖指纹无效。");
            foreach (JsonProperty property in hashes.EnumerateObject())
                if (ulong.TryParse(property.Name, out ulong id) && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: 64 } hash)
                    _fingerprints[id] = hash;
                else throw new InvalidDataException("实时纪要覆盖指纹无效。");
        }
        _restoring = true;
        try
        {
            if (sources is not null)
            {
                foreach (LiveMinutesSource source in sources) Update(source);
                bool changed = false;
                foreach (ulong missing in _notes.Coverage.Keys.Where(id => !_sources.ContainsKey(id)).ToArray())
                { _notes.Coverage.Remove(missing); _fingerprints.Remove(missing); changed = true; }
                foreach (MeetingLiveNoteItem item in _notes.Items)
                    if (!item.NeedsReview && item.Evidence.Any(e => !_sources.ContainsKey(e.SegmentId)))
                    { item.NeedsReview = true; changed = true; }
                if (changed)
                {
                    _notes.Revision = checked(_notes.Revision + 1); SaveFingerprints();
                    _notes.Extra?.Remove(ProgressKey); _notes.Extra?.Remove("source_completion");
                }
            }
        }
        finally { _restoring = false; }
    }

    public static string NoSpeakerRevision => EmptySpeaker;

    /// <summary>Replaces only newer source versions; an unstable revision immediately invalidates old evidence.</summary>
    public bool Update(LiveMinutesSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Id == 0 || source.EndMs < source.StartMs || source.Text is null || source.Text.Length > MaximumText
            || source.SpeakerRevision is null || source.SpeakerRevision.Length > 1024 || source.SpeakerLabel is null || source.SpeakerLabel.Length > 1024)
            throw new InvalidDataException("实时纪要来源句段无效。");
        lock (_gate)
        {
            if (_sources.TryGetValue(source.Id, out LiveMinutesSource? old) && old.Revision > source.Revision) return false;
            if (old == source) return false;
            if (old is null && _sources.Count >= MaximumSources) throw new InvalidDataException("实时纪要来源句段过多。");
            int size = source.Text.Length + source.SpeakerRevision.Length + source.SpeakerLabel.Length;
            int previousSize = old is null ? 0 : old.Text.Length + old.SpeakerRevision.Length + old.SpeakerLabel.Length;
            if (_sourceCharacters - previousSize + size > MaximumSourceCharacters)
                throw new InvalidDataException("实时纪要来源文字超过容量限制，已有暂存保留。");
            _sourceCharacters += size - previousSize;
            _sources[source.Id] = source;
            string currentFingerprint = Fingerprint(source);
            _currentFingerprints[source.Id] = currentFingerprint;
            bool invalidated = false;
            if (_notes.Coverage.TryGetValue(source.Id, out ulong covered)
                && (!source.Stable || covered != source.Revision || !_fingerprints.TryGetValue(source.Id, out string? fingerprint)
                    || fingerprint != currentFingerprint))
            {
                _notes.Coverage.Remove(source.Id);
                _fingerprints.Remove(source.Id);
                invalidated = true;
                SaveFingerprints();
            }
            if (_evidenceIndex.TryGetValue(source.Id, out List<MeetingLiveNoteItem>? referencing))
            {
                string textHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)));
                foreach (MeetingLiveNoteItem item in referencing)
                    if (!item.NeedsReview && item.Evidence.Any(e => e.SegmentId == source.Id &&
                    (!IsStable(source) || e.TextRevision != source.Revision || e.StartMs != source.StartMs || e.EndMs != source.EndMs
                     || e.SpeakerRevision != source.SpeakerRevision || !MatchesTextHash(e, textHash))))
                    { item.NeedsReview = true; invalidated = true; }
            }
            if (invalidated) _notes.Revision = checked(_notes.Revision + 1);
            if (!_restoring || invalidated) { _notes.Extra?.Remove("source_completion"); _notes.Extra?.Remove(ProgressKey); }
            _finalReviewed.Clear();
            _finalStarted = false;
            return invalidated;
        }
    }

    /// <summary>Prepares one bounded request. Existing items omitted from the request cannot be changed.</summary>
    public LiveMinutesRequest? Begin(bool finalStage, bool inputComplete, bool inputCancelled, IReadOnlyList<ulong[]>? gaps = null)
    {
        if (gaps is { Count: > 64 } || gaps?.Any(gap => gap is null || gap.Length != 2 || gap[1] < gap[0]) == true)
            throw new InvalidDataException("转写缺口无效或过多，无法安全发送纪要请求。");
        lock (_gate)
        {
            if (_activeRequest is not null) throw new InvalidOperationException("实时纪要已有请求正在处理。");
            if (finalStage && !_finalStarted)
            {
                _finalStarted = true;
                _finalReviewed.Clear();
                RestoreFinalProgress(inputComplete, inputCancelled, gaps ?? []);
            }
            LiveMinutesSource[] stable = _sources.Values.Where(IsStable).OrderBy(s => s.StartMs).ThenBy(s => s.Id).ToArray();
            var changed = new List<LiveMinutesSource>();
            int budget = 0, wireBudget = 0;
            foreach (LiveMinutesSource source in stable)
            {
                if (_notes.Coverage.TryGetValue(source.Id, out ulong revision) && revision == source.Revision
                    && _fingerprints.GetValueOrDefault(source.Id) == _currentFingerprints[source.Id]) continue;
                int wireSize = LiveMinutesService.SourceWireSize(source);
                if (wireSize > 85_000) throw new InvalidDataException("单个来源过长，无法安全发送；已有纪要和暂存保留。");
                if (changed.Count > 0 && budget + source.Text.Length > 12_000) break;
                if (wireBudget + wireSize > 85_000) break;
                changed.Add(source);
                budget += source.Text.Length;
                wireBudget += wireSize;
                if (changed.Count >= 80) break;
            }
            var selected = new List<MeetingLiveNoteItem>();
            var changedIds = changed.Select(source => source.Id).ToHashSet();
            var sourceMap = stable.ToDictionary(s => s.Id);
            var required = changed.ToDictionary(s => s.Id);
            IEnumerable<MeetingLiveNoteItem> candidates = _notes.Items.Where(item => !item.UserLocked
                && (finalStage ? !_finalReviewed.Contains(item.ItemId)
                    : item.NeedsReview || item.Evidence.Any(e => changedIds.Contains(e.SegmentId))));
            foreach (MeetingLiveNoteItem item in candidates)
            {
                if (selected.Count >= 50 || item.Evidence.Count == 0 || item.Evidence.Any(e => !sourceMap.ContainsKey(e.SegmentId))) continue;
                LiveMinutesSource[] additional = item.Evidence.Select(e => sourceMap[e.SegmentId]).Where(s => !required.ContainsKey(s.Id)).DistinctBy(s => s.Id).ToArray();
                int size = additional.Sum(s => s.Text.Length) + item.Text.Length;
                long wireSize = (long)LiveMinutesService.ItemWireSize(item) + additional.Sum(source => (long)LiveMinutesService.SourceWireSize(source));
                if (budget + size > 30_000 || wireBudget + wireSize > 85_000) continue;
                foreach (LiveMinutesSource source in additional) required[source.Id] = source;
                selected.Add(CloneItem(item));
                budget += size;
                wireBudget += (int)wireSize;
            }
            if (changed.Count == 0 && selected.Count == 0)
            {
                if (finalStage && candidates.Any())
                    throw new InvalidDataException("仍有未锁定的条目缺少可用来源或超过单批限制，无法标记最终整理完成；请人工核对。");
                if (finalStage) SaveFinalProgress(inputComplete, inputCancelled, gaps ?? [], completed: true);
                return null;
            }
            _notes.RequestGeneration = checked(_notes.RequestGeneration + 1);
            string id = Guid.NewGuid().ToString("D");
            _activeRequest = id;
            return new LiveMinutesRequest(id, _notes.RequestGeneration, _notes.Revision,
                required.Values.OrderBy(s => s.StartMs).ThenBy(s => s.Id).ToArray(), changed.ToArray(), selected,
                finalStage, inputComplete, inputCancelled, (gaps ?? []).Select(g => (ulong[])g.Clone()).ToArray());
        }
    }

    public void Abort(LiveMinutesRequest request)
    {
        lock (_gate) if (_activeRequest == request.RequestId) _activeRequest = null;
    }

    public bool IsCurrent(LiveMinutesRequest request)
    {
        lock (_gate) return _activeRequest == request.RequestId && request.Generation == _notes.RequestGeneration
            && request.DocumentRevision == _notes.Revision
            && request.Sources.All(source => _sources.TryGetValue(source.Id, out LiveMinutesSource? current) && current == source && IsStable(current));
    }

    /// <summary>Rejects stale or malformed responses without changing any user content.</summary>
    public bool Apply(LiveMinutesRequest request, string json)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(json);
        lock (_gate)
        {
            try
            {
                if (_activeRequest != request.RequestId || request.Generation != _notes.RequestGeneration
                    || request.DocumentRevision != _notes.Revision
                    || request.Sources.Any(s => !_sources.TryGetValue(s.Id, out LiveMinutesSource? now) || now != s || !IsStable(now)))
                    return false;
                Proposal proposal = ParseProposal(json, request);
                MeetingLiveNotes next = Clone(_notes);
                var selected = request.ExistingItems.ToDictionary(item => item.ItemId, StringComparer.Ordinal);
                var byId = next.Items.ToDictionary(item => item.ItemId, StringComparer.Ordinal);
                var newlyCreated = new List<string>();
                ulong nextRevision = checked(next.Revision + 1);
                foreach (ProposedItem proposed in proposal.Items)
                {
                    MeetingLiveNoteItem item;
                    if (proposed.Id is { } existingId)
                    {
                        if (!selected.ContainsKey(existingId) || !byId.TryGetValue(existingId, out item!) || item.UserLocked)
                            throw new InvalidDataException("AI 试图修改未提供或已锁定的纪要条目。");
                    }
                    else
                    {
                        if (next.Items.Count >= MaximumItems) throw new InvalidDataException("实时纪要条目过多。");
                        item = new MeetingLiveNoteItem { ItemId = Guid.NewGuid().ToString("D") };
                        next.Items.Add(item);
                        newlyCreated.Add(item.ItemId);
                    }
                    item.Kind = proposed.Kind; item.Text = proposed.Text; item.Status = proposed.Status;
                    item.Owner = proposed.Owner; item.Due = proposed.Due;
                    item.Evidence = proposed.Evidence.Select(source => new MeetingNoteEvidence
                    {
                        SegmentId = source.Id, TextRevision = source.Revision, SpeakerRevision = source.SpeakerRevision,
                        StartMs = source.StartMs, EndMs = source.EndMs,
                        Extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        { ["text_sha256"] = JsonSerializer.SerializeToElement(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text))), MeetingSupplementJsonContext.Default.String) }
                    }).ToList();
                    item.NeedsReview = false;
                }
                foreach (string id in proposal.RemovedIds)
                {
                    if (!selected.ContainsKey(id) || !byId.TryGetValue(id, out MeetingLiveNoteItem? item) || item.UserLocked)
                        throw new InvalidDataException("AI 试图删除未提供或已锁定的纪要条目。");
                    next.Items.Remove(item);
                }
                ValidateItems(next.Items);
                foreach (LiveMinutesSource source in request.Changed)
                {
                    next.Coverage[source.Id] = source.Revision;
                    _fingerprints[source.Id] = _currentFingerprints[source.Id];
                }
                next.Revision = nextRevision;
                _notes = next;
                RebuildEvidenceIndex();
                SaveFingerprints();
                if (request.FinalStage)
                {
                    foreach (MeetingLiveNoteItem item in request.ExistingItems) _finalReviewed.Add(item.ItemId);
                    foreach (string id in newlyCreated) _finalReviewed.Add(id);
                    var currentIds = _notes.Items.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
                    _finalReviewed.RemoveWhere(id => !currentIds.Contains(id));
                    SaveFinalProgress(request.InputComplete, request.InputCancelled, request.InputGaps, completed: false);
                }
                else { _notes.Extra?.Remove(ProgressKey); _notes.Extra?.Remove("source_completion"); }
                return true;
            }
            finally { if (_activeRequest == request.RequestId) _activeRequest = null; }
        }
    }

    public void EditAndLock(string itemId, string text, ulong? expectedRevision = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumText) throw new InvalidDataException("纪要文字为空或过长。");
        lock (_gate)
        {
            if (expectedRevision is { } revision && _notes.Revision != revision)
                throw new InvalidOperationException("纪要已更新，请重新查看后编辑。");
            MeetingLiveNoteItem item = _notes.Items.SingleOrDefault(x => x.ItemId == itemId)
                ?? throw new InvalidDataException("纪要条目不存在。");
            if (ItemCharacterCount(_notes.Items) - item.Text.Length + text.Length > MaximumItemCharacters)
                throw new InvalidDataException("实时纪要文字超过容量限制，原文未更改。");
            ulong nextRevision = checked(_notes.Revision + 1);
            item.Text = text; item.UserLocked = true;
            _notes.Revision = nextRevision;
            _finalReviewed.Clear();
            _finalStarted = false;
            _notes.Extra?.Remove(ProgressKey);
            _notes.Extra?.Remove("source_completion");
        }
    }

    public void Unlock(string itemId, ulong? expectedRevision = null)
    {
        lock (_gate)
        {
            if (expectedRevision is { } revision && _notes.Revision != revision) throw new InvalidOperationException("纪要已更新，请重新查看。");
            MeetingLiveNoteItem item = _notes.Items.SingleOrDefault(x => x.ItemId == itemId)
                ?? throw new InvalidDataException("纪要条目不存在。");
            ulong nextRevision = checked(_notes.Revision + 1);
            item.UserLocked = false;
            _notes.Revision = nextRevision;
            _finalReviewed.Clear(); _finalStarted = false;
            _notes.Extra?.Remove(ProgressKey); _notes.Extra?.Remove("source_completion");
        }
    }

    public MeetingLiveNotes Snapshot() { lock (_gate) return Clone(_notes); }
    public LiveMinutesSource[] SourceSnapshot() { lock (_gate) return _sources.Values.OrderBy(s => s.Id).ToArray(); }
    public (MeetingLiveNotes Notes, LiveMinutesSource[] Sources) Capture()
    { lock (_gate) return (Clone(_notes), _sources.Values.OrderBy(s => s.Id).ToArray()); }
    private void RebuildEvidenceIndex()
    {
        _evidenceIndex.Clear();
        foreach (MeetingLiveNoteItem item in _notes.Items)
            foreach (ulong id in item.Evidence.Select(evidence => evidence.SegmentId).Distinct())
            {
                if (!_evidenceIndex.TryGetValue(id, out List<MeetingLiveNoteItem>? items)) _evidenceIndex[id] = items = [];
                items.Add(item);
            }
    }
    public int PendingCharacters()
    {
        lock (_gate)
        {
            int count = 0;
            foreach (LiveMinutesSource source in _sources.Values.Where(IsStable))
                if (!_notes.Coverage.TryGetValue(source.Id, out ulong revision) || revision != source.Revision
                    || _fingerprints.GetValueOrDefault(source.Id) != _currentFingerprints[source.Id])
                    count = checked(count + source.Text.Length);
            return count;
        }
    }

    private void RestoreFinalProgress(bool complete, bool cancelled, IReadOnlyList<ulong[]> gaps)
    {
        if (_notes.Extra?.TryGetValue(ProgressKey, out JsonElement progress) != true || progress.ValueKind != JsonValueKind.Object
            || !progress.TryGetProperty("revision", out JsonElement revision) || !revision.TryGetUInt64(out ulong savedRevision)
            || savedRevision != _notes.Revision || !progress.TryGetProperty("complete", out JsonElement savedComplete)
            || savedComplete.ValueKind != (complete ? JsonValueKind.True : JsonValueKind.False)
            || !progress.TryGetProperty("cancelled", out JsonElement savedCancelled)
            || savedCancelled.ValueKind != (cancelled ? JsonValueKind.True : JsonValueKind.False)
            || !progress.TryGetProperty("gaps", out JsonElement savedGaps) || savedGaps.GetRawText() != GapsJson(gaps)
            || !progress.TryGetProperty("reviewed", out JsonElement reviewed) || reviewed.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement id in reviewed.EnumerateArray())
            if (id.ValueKind == JsonValueKind.String && id.GetString() is { } value) _finalReviewed.Add(value);
    }

    private static string GapsJson(IReadOnlyList<ulong[]> gaps)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) { writer.WriteStartArray(); foreach (ulong[] gap in gaps)
        { writer.WriteStartArray(); foreach (ulong value in gap) writer.WriteNumberValue(value); writer.WriteEndArray(); } writer.WriteEndArray(); }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private void SaveFinalProgress(bool complete, bool cancelled, IReadOnlyList<ulong[]> gaps, bool completed)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (!completed) writer.WriteNumber("revision", _notes.Revision);
            writer.WriteBoolean("complete", complete); writer.WriteBoolean("cancelled", cancelled);
            writer.WritePropertyName("gaps"); writer.WriteRawValue(GapsJson(gaps));
            if (!completed) { writer.WriteStartArray("reviewed"); foreach (string id in _finalReviewed.Order(StringComparer.Ordinal)) writer.WriteStringValue(id); writer.WriteEndArray(); }
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        _notes.Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (completed) { _notes.Extra.Remove(ProgressKey); _notes.Extra["source_completion"] = document.RootElement.Clone(); }
        else { _notes.Extra.Remove("source_completion"); _notes.Extra[ProgressKey] = document.RootElement.Clone(); }
    }
    private static bool IsStable(LiveMinutesSource s) => s.Stable && s.EndMs >= s.StartMs && !string.IsNullOrWhiteSpace(s.Text);
    private static bool MatchesTextHash(MeetingNoteEvidence evidence, string expected)
        => evidence.Extra?.TryGetValue("text_sha256", out JsonElement hash) == true
            && hash.ValueKind == JsonValueKind.String && hash.GetString() == expected;
    private static long ItemCharacterCount(IEnumerable<MeetingLiveNoteItem> items)
        => items.Sum(item => (long)item.ItemId.Length + item.Kind.Length + item.Text.Length + item.Status.Length
            + (item.Owner?.Length ?? 0) + (item.Due?.Length ?? 0));

    private static void ValidateItems(IReadOnlyList<MeetingLiveNoteItem> items)
    {
        if (items.Count > MaximumItems || items.Any(item => item.ItemId.Length > 128 || item.Kind.Length > 32
            || item.Text.Length > MaximumText || item.Status.Length > 200 || item.Owner?.Length > 512
            || item.Due?.Length > 512 || item.Evidence.Count > 100)
            || ItemCharacterCount(items) > MaximumItemCharacters || items.Sum(item => (long)item.Evidence.Count) > MaximumEvidence)
            throw new InvalidDataException("实时纪要条目或来源引用超过容量限制，原文未更改。");
    }
    private static MeetingLiveNotes Clone(MeetingLiveNotes notes)
        => JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(notes, MeetingSupplementJsonContext.Default.MeetingLiveNotes),
            MeetingSupplementJsonContext.Default.MeetingLiveNotes) ?? throw new InvalidDataException("无法复制实时纪要。");
    private static MeetingLiveNoteItem CloneItem(MeetingLiveNoteItem item)
    {
        var wrapper = new MeetingLiveNotes { Items = [item] };
        return Clone(wrapper).Items[0];
    }

    private void SaveFingerprints()
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var pair in _fingerprints.OrderBy(pair => pair.Key)) writer.WriteString(pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), pair.Value);
            writer.WriteEndObject();
        }
        using JsonDocument json = JsonDocument.Parse(bytes.ToArray());
        _notes.Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        _notes.Extra[FingerprintsKey] = json.RootElement.Clone();
    }

    public static string Fingerprint(LiveMinutesSource source)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("opencap-live-coverage-v2\0"u8);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(number, source.StartMs); hash.AppendData(number);
        BinaryPrimitives.WriteUInt64LittleEndian(number, source.EndMs); hash.AppendData(number);
        byte[] speaker = Encoding.UTF8.GetBytes(source.SpeakerRevision);
        BinaryPrimitives.WriteUInt64LittleEndian(number, checked((ulong)speaker.Length)); hash.AppendData(number);
        hash.AppendData(speaker); hash.AppendData(Encoding.UTF8.GetBytes(source.Text));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private sealed record Proposal(IReadOnlyList<ProposedItem> Items, IReadOnlyList<string> RemovedIds);
    private sealed record ProposedItem(string? Id, string Kind, string Text, string Status, string? Owner, string? Due,
        IReadOnlyList<LiveMinutesSource> Evidence);

    private static Proposal ParseProposal(string response, LiveMinutesRequest request)
    {
        if (response.Length > 2_000_000) throw new InvalidDataException("实时纪要响应过长。");
        string text = response.Trim();
        if (text.StartsWith("```json\n", StringComparison.OrdinalIgnoreCase) && text.EndsWith("```", StringComparison.Ordinal)) text = text[8..^3].Trim();
        try
        {
            using JsonDocument json = JsonDocument.Parse(text);
            JsonElement root = json.RootElement;
            EnsureObject(root, "items", "removed_item_ids");
            if (!root.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 1000)
                throw new InvalidDataException("实时纪要结果缺少条目列表。");
            var sources = request.Sources.ToDictionary(s => s.Id);
            var found = new HashSet<string>(StringComparer.Ordinal);
            var proposed = new List<ProposedItem>();
            foreach (JsonElement entry in items.EnumerateArray())
            {
                EnsureObject(entry, "item_id", "kind", "text", "status", "owner", "due", "evidence");
                string? id = OptionalString(entry, "item_id", 128);
                if (id is not null && !found.Add(id)) throw new InvalidDataException("实时纪要响应重复修改同一条目。");
                string kind = RequiredString(entry, "kind", 32), body = RequiredString(entry, "text", MaximumText), status = RequiredString(entry, "status", 200);
                if (!Kinds.Contains(kind)) throw new InvalidDataException("实时纪要类型无效。");
                string? owner = OptionalString(entry, "owner", 512), due = OptionalString(entry, "due", 512);
                if (!entry.TryGetProperty("evidence", out JsonElement evidence) || evidence.ValueKind != JsonValueKind.Array
                    || evidence.GetArrayLength() is < 1 or > 100) throw new InvalidDataException("纪要条目缺少来源句段。");
                var evidenceSources = new List<LiveMinutesSource>();
                var ids = new HashSet<ulong>();
                foreach (JsonElement reference in evidence.EnumerateArray())
                {
                    EnsureObject(reference, "segment_id", "text_revision");
                    if (!reference.TryGetProperty("segment_id", out JsonElement sid) || !sid.TryGetUInt64(out ulong segmentId)
                        || !reference.TryGetProperty("text_revision", out JsonElement rev) || !rev.TryGetUInt64(out ulong revision)
                        || !ids.Add(segmentId) || !sources.TryGetValue(segmentId, out LiveMinutesSource? source) || source.Revision != revision)
                        throw new InvalidDataException("实时纪要引用了未知或过期的来源句段。");
                    evidenceSources.Add(source);
                }
                proposed.Add(new ProposedItem(id, kind, body, status, owner, due, evidenceSources));
            }
            var removed = new List<string>();
            if (root.TryGetProperty("removed_item_ids", out JsonElement remove))
            {
                if (remove.ValueKind != JsonValueKind.Array || remove.GetArrayLength() > 1000) throw new InvalidDataException("删除列表无效。");
                foreach (JsonElement item in remove.EnumerateArray())
                {
                    string? id = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || !found.Add(id)) throw new InvalidDataException("删除的纪要条目无效或重复。");
                    removed.Add(id);
                }
            }
            return new Proposal(proposed, removed);
        }
        catch (JsonException error) { throw new InvalidDataException("实时纪要响应不是有效 JSON。", error); }
    }

    private static void EnsureObject(JsonElement value, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("实时纪要响应结构无效。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !names.Add(property.Name))
                throw new InvalidDataException("实时纪要响应含未知或重复字段。");
    }
    private static string RequiredString(JsonElement value, string name, int maximum)
        => OptionalString(value, name, maximum) is { } text && !string.IsNullOrWhiteSpace(text) ? text
            : throw new InvalidDataException("实时纪要字段缺失：" + name);
    private static string? OptionalString(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out JsonElement item) || item.ValueKind == JsonValueKind.Null) return null;
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text || text.Length > maximum)
            throw new InvalidDataException("实时纪要字段无效：" + name);
        return text;
    }
}
