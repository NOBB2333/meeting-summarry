using Microsoft.Data.Sqlite;

namespace OpenCap.Core.Simple;

public sealed record SearchHit(
    string MeetingId,
    string MeetingTitle,
    string FolderPath,
    string Kind,
    long StartMs,
    string Snippet);

/// <summary>Lightweight rebuildable SQLite search index for meeting titles, transcripts, summaries, and notes.</summary>
public sealed class MeetingSearchIndex : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

    public MeetingSearchIndex(string dbPath)
    {
        string? dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS docs (
                meeting_id TEXT NOT NULL,
                title TEXT NOT NULL,
                folder TEXT NOT NULL,
                kind TEXT NOT NULL,
                start_ms INTEGER NOT NULL,
                body TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_docs_meeting ON docs(meeting_id);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Rebuild(MeetingStore store)
    {
        List<MeetingMeta> meetings = store.ListMeetings();
        lock (_gate)
        {
        using SqliteTransaction tx = _connection.BeginTransaction();
        using (SqliteCommand clear = _connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM docs;";
            clear.ExecuteNonQuery();
        }
        using SqliteCommand insert = _connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO docs (meeting_id, title, folder, kind, start_ms, body) VALUES ($id, $t, $f, $k, $s, $b);";
        var pId = insert.Parameters.Add("$id", SqliteType.Text);
        var pTitle = insert.Parameters.Add("$t", SqliteType.Text);
        var pFolder = insert.Parameters.Add("$f", SqliteType.Text);
        var pKind = insert.Parameters.Add("$k", SqliteType.Text);
        var pStart = insert.Parameters.Add("$s", SqliteType.Integer);
        var pBody = insert.Parameters.Add("$b", SqliteType.Text);

        foreach (MeetingMeta meta in meetings)
        {
            MeetingDetail detail = store.LoadDetail(meta);
            pId.Value = meta.Id;
            pTitle.Value = meta.Title;
            pFolder.Value = meta.FolderPath;

            pKind.Value = "标题"; pStart.Value = 0; pBody.Value = meta.Title; insert.ExecuteNonQuery();
            if (!string.IsNullOrWhiteSpace(detail.SummaryMarkdown))
            {
                pKind.Value = "纪要"; pStart.Value = 0; pBody.Value = detail.SummaryMarkdown; insert.ExecuteNonQuery();
            }
            if (!string.IsNullOrWhiteSpace(detail.Notes))
            {
                pKind.Value = "笔记"; pStart.Value = 0; pBody.Value = detail.Notes; insert.ExecuteNonQuery();
            }
            foreach (SimpleSegment seg in detail.Segments)
            {
                if (seg.Deleted || string.IsNullOrWhiteSpace(seg.Text)) continue;
                pKind.Value = "逐字稿"; pStart.Value = seg.StartMs; pBody.Value = seg.Text; insert.ExecuteNonQuery();
            }
        }
        tx.Commit();
        }
    }

    public List<SearchHit> Search(string query, int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        string like = $"%{query.Trim()}%";
        lock (_gate)
        {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT meeting_id, title, folder, kind, start_ms, body
            FROM docs
            WHERE title LIKE $q OR body LIKE $q
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$q", like);
        cmd.Parameters.AddWithValue("$lim", limit);
        var hits = new List<SearchHit>();
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string body = reader.GetString(5);
            string snippet = body.Length > 140 ? body[..140] + "…" : body;
            hits.Add(new SearchHit(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                snippet));
        }
        return hits;
        }
    }

    public void Dispose() { lock (_gate) _connection.Dispose(); }
}
