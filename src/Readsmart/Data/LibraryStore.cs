using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Readsmart.Search;
using Readsmart.Sync;

namespace Readsmart.Data;

/// <summary>A document as Readwise describes it. Null <see cref="Chunks"/> leaves its text alone.</summary>
public sealed record DocumentWrite
{
    public required string Id { get; init; }
    public required string Source { get; init; }
    public required string Url { get; init; }
    public string? SourceUrl { get; init; }
    public string Title { get; init; } = "";
    public string Author { get; init; } = "";
    public string Site { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Notes { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string Category { get; init; } = "";
    public string Location { get; init; } = "";
    public string? ImageUrl { get; init; }
    public int? WordCount { get; init; }
    public string? ReadingTime { get; init; }
    public double ReadingProgress { get; init; }
    public string? PublishedAt { get; init; }
    public string? SavedAt { get; init; }
    public string? UpdatedAt { get; init; }
    public string? FirstOpenedAt { get; init; }
    public string? LastOpenedAt { get; init; }
    public string? ContentHash { get; init; }
    public IReadOnlyList<Chunk>? Chunks { get; init; }
}

public sealed record AnnotationWrite
{
    public required string Id { get; init; }
    public required string Source { get; init; }
    public required string Kind { get; init; }
    public required string ParentId { get; init; }
    public string Text { get; init; } = "";
    public string Note { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Url { get; init; }
    public int? Position { get; init; }
    public string? CreatedAt { get; init; }
}

public sealed record DocumentRow(
    int Rid, string Id, string Source, string Url, string? SourceUrl, string Title, string Author, string Site, string Summary,
    string Notes, IReadOnlyList<string> Tags, string Category, string Location, string? ImageUrl, int? WordCount,
    string? ReadingTime, double ReadingProgress, string? PublishedAt, string? SavedAt, string? UpdatedAt, string? FirstOpenedAt,
    string? LastOpenedAt, int PassageCount, int HighlightCount);

public sealed record AnnotationRow(string Id, string Kind, string Text, string Note, IReadOnlyList<string> Tags, string? Url, string? CreatedAt);

public sealed record PassageRow(long Pid, int Ord, string Heading, string Text, int Overlap, int Tokens);

public sealed record LocationCount(string Location, int Documents);

public sealed record PendingPassage(long Pid, int Rid, string Kind, string Title, string Text);

public sealed record PassageCounts(int Embedded, int Total);

/// <summary>Announced after a commit, so the in-memory vectors follow the table.</summary>
public interface IPassageObserver
{
    void Removed(string userId, IReadOnlyCollection<long> pids);
    void Cleared(string userId);
}

/// <summary>
/// The only code that reads or writes anyone's documents. Every method takes the user ID
/// first and puts it in the WHERE clause; it comes from a verified token, never from a tool
/// argument.
/// </summary>
public sealed class LibraryStore(Database db, TimeProvider clock)
{
    public const string DocumentColumns = """
        d.rid, d.id, d.source, d.url, d.source_url, d.title, d.author, d.site, d.summary, d.notes, d.tags, d.category,
        d.location, d.image_url, d.word_count, d.reading_time, d.reading_progress, d.published_at, d.saved_at, d.updated_at,
        d.first_opened_at, d.last_opened_at, d.passage_count, d.highlight_count
        """;

    private IPassageObserver? _observer;

    public void Observe(IPassageObserver observer) => _observer = observer;

    public static DocumentRow MapDocument(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.Text(4), r.GetString(5), r.GetString(6), r.GetString(7),
        r.GetString(8), r.GetString(9), ParseTags(r.GetString(10)), r.GetString(11), r.GetString(12), r.Text(13), r.Int(14),
        r.Text(15), r.GetDouble(16), r.Text(17), r.Text(18), r.Text(19), r.Text(20), r.Text(21), r.GetInt32(22), r.GetInt32(23));

    private static List<string> ParseTags(string json) => JsonSerializer.Deserialize<List<string>>(json) ?? [];

    public static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    // Reading

    public DocumentRow? Document(string userId, string id) => db.Read(c =>
        c.Query($"SELECT {DocumentColumns} FROM documents d WHERE d.user_id = $u AND d.id = $id", MapDocument,
            ("$u", userId), ("$id", id)).FirstOrDefault());

    public Dictionary<int, DocumentRow> Documents(string userId, IReadOnlyCollection<int> rids) => db.Read(c =>
        c.Query($"SELECT {DocumentColumns} FROM documents d WHERE d.user_id = $u AND d.rid IN (SELECT value FROM json_each($rids))",
            MapDocument, ("$u", userId), ("$rids", JsonSerializer.Serialize(rids))).ToDictionary(d => d.Rid));

    public List<AnnotationRow> Annotations(string userId, int rid) => db.Read(c =>
        c.Query("""
            SELECT a.id, a.kind, a.text, a.note, a.tags, a.url, a.created_at FROM annotations a
            WHERE a.user_id = $u AND a.rid = $rid
              AND (a.kind = 'highlight' OR NOT EXISTS (SELECT 1 FROM annotations p WHERE p.user_id = $u AND p.id = a.parent_id))
            ORDER BY a.position IS NULL, a.position, a.created_at, a.id
            """,
            r => new AnnotationRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseTags(r.GetString(4)), r.Text(5), r.Text(6)),
            ("$u", userId), ("$rid", rid)));

    /// <summary>The document a highlight belongs to, or null when the ID isn't a highlight's.</summary>
    public string? DocumentOfAnnotation(string userId, string annotationId) => db.Read(c =>
        c.Scalar<string>("""
            SELECT d.id FROM annotations a JOIN documents d ON d.rid = a.rid WHERE a.user_id = $u AND a.id = $id
            """, ("$u", userId), ("$id", annotationId)));

    public List<PassageRow> Passages(string userId, int rid, int fromOrd, int limit) => db.Read(c =>
        c.Query("""
            SELECT pid, ord, heading, text, overlap, tokens FROM passages
            WHERE user_id = $u AND rid = $rid AND kind = 'passage' AND ord >= $from ORDER BY ord LIMIT $limit
            """,
            r => new PassageRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5)),
            ("$u", userId), ("$rid", rid), ("$from", fromOrd), ("$limit", limit)));

    public List<LocationCount> CountByLocation(string userId, SearchFilter? filter = null) => db.Read(c =>
    {
        var where = (filter ?? SearchFilter.None).ToSql(userId);
        return c.Query($"SELECT d.location, count(*) FROM documents d WHERE {where.Text} GROUP BY d.location ORDER BY 2 DESC, 1",
            r => new LocationCount(r.GetString(0), r.GetInt32(1)), where.Args);
    });

    public int CountHighlights(string userId) => db.Read(c =>
        c.Scalar<int>("SELECT count(*) FROM annotations WHERE user_id = $u AND kind = 'highlight'", ("$u", userId)));

    public (List<DocumentRow> Rows, int Total) Browse(string userId, SearchFilter filter, string orderBy, bool descending, int offset, int limit) => db.Read(c =>
    {
        // From a fixed set, never from input: this is the one place a column name varies.
        var column = orderBy switch
        {
            "saved" => "d.saved_at",
            "opened" => "d.last_opened_at",
            "published" => "d.published_at",
            _ => throw new ArgumentOutOfRangeException(nameof(orderBy)),
        };
        var direction = descending ? "DESC" : "ASC";
        var where = filter.ToSql(userId);
        var total = c.Scalar<int>($"SELECT count(*) FROM documents d WHERE {where.Text}", where.Args);
        var rows = c.Query(
            $"""
            SELECT {DocumentColumns} FROM documents d WHERE {where.Text}
            ORDER BY {column} IS NULL, {column} {direction}, d.rid {direction} LIMIT $limit OFFSET $offset
            """, MapDocument, [.. where.Args, ("$limit", limit), ("$offset", offset)]);
        return (rows, total);
    });

    public List<(string Tag, int Documents)> Tags(string userId, int limit) => db.Read(c =>
        c.Query("""
            SELECT t.value, count(*) FROM documents d, json_each(d.tags) t WHERE d.user_id = $u
            GROUP BY t.value ORDER BY 2 DESC, 1 LIMIT $limit
            """, r => (r.GetString(0), r.GetInt32(1)), ("$u", userId), ("$limit", limit)));

    public Dictionary<string, string?> ContentHashes(string userId, IReadOnlyCollection<string> ids) => db.Read(c =>
        c.Query("SELECT id, content_hash FROM documents WHERE user_id = $u AND id IN (SELECT value FROM json_each($ids))",
            r => (Id: r.GetString(0), Hash: r.Text(1)), ("$u", userId), ("$ids", JsonSerializer.Serialize(ids)))
        .ToDictionary(r => r.Id, r => r.Hash));

    // Writing

    /// <summary>Stores one page of a sync: documents first, so their highlights find them.</summary>
    public async Task StoreAsync(string userId, IReadOnlyList<DocumentWrite> documents, IReadOnlyList<AnnotationWrite> annotations, CancellationToken ct = default)
    {
        var removed = new List<long>();
        await db.WriteAsync(c =>
        {
            removed.Clear();
            var now = clock.GetUtcNow().ToStored();
            foreach (var document in documents)
            {
                UpsertDocument(c, userId, document, now, removed);
            }

            foreach (var annotation in annotations)
            {
                UpsertAnnotation(c, userId, annotation, now, removed);
            }

            LinkAnnotations(c, userId);
        }, ct);
        if (removed.Count > 0) _observer?.Removed(userId, removed);
    }

    private static void UpsertDocument(SqliteConnection c, string userId, DocumentWrite d, string now, List<long> removed)
    {
        var rid = c.Scalar<int>("""
            INSERT INTO documents (user_id, id, source, url, source_url, title, author, site, summary, notes, tags, tags_text,
                category, location, image_url, word_count, reading_time, reading_progress, published_at, saved_at, updated_at,
                first_opened_at, last_opened_at, synced_at)
            VALUES ($u, $id, $source, $url, $source_url, $title, $author, $site, $summary, $notes, $tags, $tags_text, $category,
                $location, $image, $words, $time, $progress, $published, $saved, $updated, $first, $last, $now)
            ON CONFLICT (user_id, id) DO UPDATE SET url = $url, source_url = $source_url, title = $title, author = $author,
                site = $site, summary = $summary, notes = $notes, tags = $tags, tags_text = $tags_text, category = $category,
                location = $location, image_url = $image, word_count = $words, reading_time = $time, reading_progress = $progress,
                published_at = $published, saved_at = $saved, updated_at = $updated, first_opened_at = $first,
                last_opened_at = $last, synced_at = $now
            RETURNING rid
            """,
            ("$u", userId), ("$id", d.Id), ("$source", d.Source), ("$url", d.Url), ("$source_url", d.SourceUrl), ("$title", d.Title),
            ("$author", d.Author), ("$site", d.Site), ("$summary", d.Summary), ("$notes", d.Notes),
            ("$tags", JsonSerializer.Serialize(d.Tags)), ("$tags_text", string.Join(", ", d.Tags)), ("$category", d.Category),
            ("$location", d.Location), ("$image", d.ImageUrl), ("$words", d.WordCount), ("$time", d.ReadingTime),
            ("$progress", d.ReadingProgress), ("$published", d.PublishedAt), ("$saved", d.SavedAt), ("$updated", d.UpdatedAt),
            ("$first", d.FirstOpenedAt), ("$last", d.LastOpenedAt), ("$now", now));

        ReplaceMeta(c, userId, rid, d, removed);

        if (d.Chunks is null) return;

        // Keep passages whose text survived an edit, along with their embeddings.
        var existing = c.Query("SELECT pid, heading, text, overlap FROM passages WHERE rid = $rid AND kind = 'passage' ORDER BY ord",
                r => (Pid: r.GetInt64(0), Key: (r.GetString(1), r.GetString(2), r.GetInt32(3))), ("$rid", rid))
            .GroupBy(p => p.Key)
            .ToDictionary(g => g.Key, g => new Queue<long>(g.Select(p => p.Pid)));

        for (var i = 0; i < d.Chunks.Count; i++)
        {
            var chunk = d.Chunks[i];
            if (existing.TryGetValue((chunk.Heading, chunk.Text, chunk.Overlap), out var pids) && pids.TryDequeue(out var pid))
            {
                c.Run("UPDATE passages SET ord = $ord WHERE pid = $pid", ("$ord", i + 1), ("$pid", pid));
                continue;
            }

            c.Run("""
                INSERT INTO passages (user_id, rid, kind, ord, heading, text, overlap, tokens)
                VALUES ($u, $rid, 'passage', $ord, $heading, $text, $overlap, $tokens)
                """,
                ("$u", userId), ("$rid", rid), ("$ord", i + 1), ("$heading", chunk.Heading), ("$text", chunk.Text),
                ("$overlap", chunk.Overlap), ("$tokens", chunk.Tokens));
        }

        RemovePassages(c, existing.Values.SelectMany(q => q), removed);
        c.Run("UPDATE documents SET content_hash = $hash, passage_count = $count WHERE rid = $rid",
            ("$hash", d.ContentHash), ("$count", d.Chunks.Count), ("$rid", rid));
    }

    private static void ReplaceMeta(SqliteConnection c, string userId, int rid, DocumentWrite d, List<long> removed)
    {
        var byline = string.Join(" · ", new[] { d.Author, d.Site }.Where(s => s.Length > 0).Distinct());
        var text = string.Join("\n", new[] { d.Title, byline, d.Summary }.Where(s => s.Length > 0));

        var existing = c.Query("SELECT pid, text FROM passages WHERE rid = $rid AND kind = 'meta'",
            r => (Pid: r.GetInt64(0), Text: r.GetString(1)), ("$rid", rid));
        if (existing.Count == 1 && existing[0].Text == text) return;

        RemovePassages(c, existing.Select(e => e.Pid), removed);
        if (text.Length > 0)
        {
            c.Run("INSERT INTO passages (user_id, rid, kind, text, tokens) VALUES ($u, $rid, 'meta', $text, $tokens)",
                ("$u", userId), ("$rid", rid), ("$text", text), ("$tokens", Chunker.EstimateTokens(text)));
        }
    }

    private static void RemovePassages(SqliteConnection c, IEnumerable<long> pids, List<long> removed)
    {
        foreach (var pid in pids.ToList())
        {
            c.Run("DELETE FROM passages WHERE pid = $pid", ("$pid", pid));
            removed.Add(pid);
        }
    }

    private static void UpsertAnnotation(SqliteConnection c, string userId, AnnotationWrite a, string now, List<long> removed)
    {
        var old = c.Query("SELECT text, note FROM annotations WHERE user_id = $u AND id = $id",
            r => (Text: r.GetString(0), Note: r.GetString(1)), ("$u", userId), ("$id", a.Id)).Cast<(string Text, string Note)?>().FirstOrDefault();

        // A highlight carries its note. When it arrives without one, a separate note record
        // stored earlier may still hold it.
        var note = a.Note.Length > 0 || a.Kind == "note" ? a.Note : c.Scalar<string>(
            "SELECT text FROM annotations WHERE user_id = $u AND parent_id = $id AND kind = 'note' ORDER BY id LIMIT 1",
            ("$u", userId), ("$id", a.Id)) ?? "";

        c.Run("""
            INSERT INTO annotations (user_id, id, source, kind, parent_id, text, note, tags, url, position, created_at, synced_at)
            VALUES ($u, $id, $source, $kind, $parent, $text, $note, $tags, $url, $position, $created, $now)
            ON CONFLICT (user_id, id) DO UPDATE SET kind = $kind, parent_id = $parent, text = $text, note = $note, tags = $tags,
                url = $url, position = $position, created_at = $created, synced_at = $now,
                rid = CASE WHEN parent_id = $parent THEN rid END
            """,
            ("$u", userId), ("$id", a.Id), ("$source", a.Source), ("$kind", a.Kind), ("$parent", a.ParentId), ("$text", a.Text),
            ("$note", note), ("$tags", JsonSerializer.Serialize(a.Tags)), ("$url", a.Url), ("$position", a.Position),
            ("$created", a.CreatedAt), ("$now", now));

        if (old is { } before && (before.Text != a.Text || before.Note != note)) RemoveAnnotationPassages(c, userId, a.Id, removed);

        if (a.Kind == "note" && a.Text.Length > 0
            && c.Run("UPDATE annotations SET note = $note WHERE user_id = $u AND id = $id AND kind = 'highlight' AND note <> $note",
                ("$note", a.Text), ("$u", userId), ("$id", a.ParentId)) > 0)
        {
            RemoveAnnotationPassages(c, userId, a.ParentId, removed);
        }
    }

    private static void RemoveAnnotationPassages(SqliteConnection c, string userId, string annotationId, List<long> removed) =>
        RemovePassages(c, c.Query("SELECT pid FROM passages WHERE user_id = $u AND annotation_id = $id", r => r.GetInt64(0),
            ("$u", userId), ("$id", annotationId)), removed);

    /// <summary>
    /// Attaches highlights to documents that have now arrived, and indexes any that aren't yet.
    /// A list page can hold a highlight long before its document.
    /// </summary>
    private static void LinkAnnotations(SqliteConnection c, string userId)
    {
        c.Run("""
            UPDATE annotations SET rid = (SELECT d.rid FROM documents d WHERE d.user_id = $u AND d.id = annotations.parent_id)
            WHERE user_id = $u AND rid IS NULL
            """, ("$u", userId));
        c.Run("""
            UPDATE annotations SET rid = (SELECT p.rid FROM annotations p WHERE p.user_id = $u AND p.id = annotations.parent_id)
            WHERE user_id = $u AND rid IS NULL AND kind = 'note'
            """, ("$u", userId));

        var added = c.Query("""
            INSERT INTO passages (user_id, rid, kind, annotation_id, text, tokens)
            SELECT a.user_id, a.rid, a.kind, a.id,
                   trim(a.text || CASE WHEN a.note <> '' THEN char(10) || char(10) || a.note ELSE '' END, char(10)),
                   (length(a.text) + length(a.note)) / 4
            FROM annotations a
            WHERE a.user_id = $u AND a.rid IS NOT NULL AND (a.text <> '' OR a.note <> '')
              AND NOT EXISTS (SELECT 1 FROM passages p WHERE p.user_id = $u AND p.annotation_id = a.id)
              AND (a.kind = 'highlight' OR NOT EXISTS (SELECT 1 FROM annotations h WHERE h.user_id = $u AND h.id = a.parent_id))
            RETURNING rid
            """, r => r.GetInt32(0), ("$u", userId));

        Recount(c, added.Distinct());
    }

    private static void Recount(SqliteConnection c, IEnumerable<int> rids) => c.Run("""
        UPDATE documents SET highlight_count =
            (SELECT count(*) FROM annotations a WHERE a.rid = documents.rid AND a.kind = 'highlight')
        WHERE rid IN (SELECT value FROM json_each($rids))
        """, ("$rids", JsonSerializer.Serialize(rids)));

    public async Task DeleteDocumentsAsync(string userId, IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        var args = new (string, object?)[] { ("$u", userId), ("$ids", JsonSerializer.Serialize(ids)) };
        var removed = await db.WriteAsync(c =>
        {
            var pids = c.Query("""
                SELECT p.pid FROM passages p JOIN documents d ON d.rid = p.rid
                WHERE d.user_id = $u AND d.id IN (SELECT value FROM json_each($ids))
                """, r => r.GetInt64(0), args);
            c.Run("DELETE FROM documents WHERE user_id = $u AND id IN (SELECT value FROM json_each($ids))", args);
            // Highlights whose document never arrived have no row to cascade from.
            c.Run("DELETE FROM annotations WHERE user_id = $u AND parent_id IN (SELECT value FROM json_each($ids))", args);
            return pids;
        }, ct);
        if (removed.Count > 0) _observer?.Removed(userId, removed);
    }

    public async Task DeleteAnnotationsAsync(string userId, IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        var removed = new List<long>();
        await db.WriteAsync(c =>
        {
            removed.Clear();
            foreach (var id in ids)
            {
                var row = c.Query("SELECT kind, parent_id, rid FROM annotations WHERE user_id = $u AND id = $id",
                    r => (Kind: r.GetString(0), Parent: r.GetString(1), Rid: r.Int(2)), ("$u", userId), ("$id", id)).FirstOrDefault();
                if (row.Kind is null) continue;

                RemoveAnnotationPassages(c, userId, id, removed);
                c.Run("DELETE FROM annotations WHERE user_id = $u AND id = $id", ("$u", userId), ("$id", id));
                if (row.Kind == "highlight")
                {
                    c.Run("DELETE FROM annotations WHERE user_id = $u AND parent_id = $id", ("$u", userId), ("$id", id));
                }
                else if (c.Run("UPDATE annotations SET note = '' WHERE user_id = $u AND id = $id AND note <> ''",
                    ("$u", userId), ("$id", row.Parent)) > 0)
                {
                    RemoveAnnotationPassages(c, userId, row.Parent, removed);
                }

                if (row.Rid is { } rid) Recount(c, [rid]);
            }

            LinkAnnotations(c, userId);
        }, ct);
        if (removed.Count > 0) _observer?.Removed(userId, removed);
    }

    /// <summary>Applies to the mirror what Readwise has just accepted.</summary>
    public async Task ApplyPatchAsync(string userId, string id, string? location, IReadOnlyList<string>? tags, string? notes, bool? seen, double? progress, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().ToStored();
        await db.WriteAsync(c => c.Run("""
            UPDATE documents SET
                location = COALESCE($location, location),
                tags = COALESCE($tags, tags), tags_text = COALESCE($tags_text, tags_text),
                notes = COALESCE($notes, notes),
                reading_progress = COALESCE($progress, reading_progress),
                first_opened_at = CASE $seen WHEN 1 THEN COALESCE(first_opened_at, $now) WHEN 0 THEN NULL ELSE first_opened_at END,
                last_opened_at = CASE $seen WHEN 1 THEN COALESCE(last_opened_at, $now) WHEN 0 THEN NULL ELSE last_opened_at END
            WHERE user_id = $u AND id = $id
            """,
            ("$u", userId), ("$id", id), ("$location", location), ("$tags", tags is null ? null : JsonSerializer.Serialize(tags)),
            ("$tags_text", tags is null ? null : string.Join(", ", tags)), ("$notes", notes), ("$progress", progress),
            ("$seen", seen is { } s ? (s ? 1 : 0) : null), ("$now", now)), ct);
    }

    /// <summary>IDs in the mirror that a full listing, begun at <paramref name="listedFrom"/>, didn't include.</summary>
    public (List<string> Documents, List<string> Annotations) MissingFrom(string userId, HashSet<string> listed, DateTimeOffset listedFrom, bool readerOnly) => db.Read(c =>
    {
        var before = listedFrom.ToStored();
        var source = readerOnly ? " AND source = 'reader'" : "";
        List<string> Missing(string table) => c.Query(
                $"SELECT id FROM {table} WHERE user_id = $u AND synced_at < $before{source}",
                r => r.GetString(0), ("$u", userId), ("$before", before))
            .Where(id => !listed.Contains(id)).ToList();
        return (Missing("documents"), Missing("annotations"));
    });

    public void NotifyCleared(string userId) => _observer?.Cleared(userId);

    // Embedding queue

    private static string EmbeddedKinds(bool fullText) => fullText ? "" : " AND p.kind <> 'passage'";

    /// <summary>What to embed next: titles and highlights first, then text, newest documents first.</summary>
    public List<PendingPassage> PendingPassages(string userId, int limit, bool fullText) => db.Read(c =>
        c.Query($"""
            SELECT p.pid, p.rid, p.kind, d.title, p.text FROM passages p JOIN documents d ON d.rid = p.rid
            WHERE p.user_id = $u AND p.embedded = 0{EmbeddedKinds(fullText)}
            ORDER BY p.kind = 'passage', p.rid DESC, p.ord LIMIT $limit
            """,
            r => new PendingPassage(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4)),
            ("$u", userId), ("$limit", limit)));

    public List<string> UsersWithPendingPassages(bool fullText) => db.Read(c =>
        c.Query($"SELECT u.id FROM users u WHERE EXISTS (SELECT 1 FROM passages p WHERE p.user_id = u.id AND p.embedded = 0{EmbeddedKinds(fullText)}) ORDER BY u.id",
            r => r.GetString(0)));

    /// <summary>
    /// Titles and highlights spread evenly across a library, for making up searches whose
    /// answers are known. The same library always gives the same ones.
    /// </summary>
    public (List<(string Id, string Text)> Titles, List<(string Id, string Text)> Highlights) Sample(string userId, int count) => db.Read(c =>
    {
        List<(string, string)> Pick(string rows)
        {
            var all = c.Query(rows, r => (r.GetString(0), r.GetString(1)), ("$u", userId));
            return [.. Enumerable.Range(0, Math.Min(count, all.Count)).Select(i => all[(int)((long)i * all.Count / Math.Min(count, all.Count))])];
        }

        return (Pick("SELECT id, title FROM documents WHERE user_id = $u AND title <> '' ORDER BY rid"),
            Pick("SELECT d.id, a.text FROM annotations a JOIN documents d ON d.rid = a.rid WHERE a.user_id = $u AND a.kind = 'highlight' AND a.text <> '' ORDER BY a.id"));
    });

    public PassageCounts CountPassages(string userId, bool fullText) => db.Read(c =>
        c.Query($"SELECT COALESCE(sum(p.embedded), 0), count(*) FROM passages p WHERE p.user_id = $u{EmbeddedKinds(fullText)}",
            r => new PassageCounts(r.GetInt32(0), r.GetInt32(1)), ("$u", userId)).Single());

    /// <summary>Stores embeddings, skipping passages deleted since. Returns the ones stored.</summary>
    public Task<HashSet<long>> SaveVectorsAsync(string userId, IReadOnlyList<(long Pid, byte[] Vector)> vectors, CancellationToken ct = default) =>
        db.WriteAsync(c =>
        {
            var stored = new HashSet<long>();
            foreach (var (pid, vector) in vectors)
            {
                if (c.Run("UPDATE passages SET embedded = 1 WHERE pid = $pid AND user_id = $u", ("$pid", pid), ("$u", userId)) == 0) continue;
                c.Run("INSERT OR REPLACE INTO vectors (pid, vec) VALUES ($pid, $vec)", ("$pid", pid), ("$vec", vector));
                stored.Add(pid);
            }

            return stored;
        }, ct);

    public void ReadVectors(string userId, Action<long, int, string, byte[]> each) => db.Read(c =>
    {
        using var command = c.Command("""
            SELECT p.pid, p.rid, p.kind, v.vec FROM passages p JOIN vectors v ON v.pid = p.pid WHERE p.user_id = $u ORDER BY p.pid
            """, ("$u", userId));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            each(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), (byte[])reader.GetValue(3));
        }

        return true;
    });

    /// <summary>Drops every embedding when the model changes: vectors from two models don't compare.</summary>
    public Task UseEmbeddingModelAsync(string model, CancellationToken ct = default) => db.WriteAsync(c =>
    {
        if (c.Scalar<string>("SELECT value FROM meta WHERE key = 'embedding_model'") == model) return;
        c.Run("DELETE FROM vectors");
        c.Run("UPDATE passages SET embedded = 0 WHERE embedded = 1");
        c.Run("INSERT INTO meta (key, value) VALUES ('embedding_model', $m) ON CONFLICT (key) DO UPDATE SET value = $m", ("$m", model));
    }, ct);
}
