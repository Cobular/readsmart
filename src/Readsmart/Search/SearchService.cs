using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Readsmart.Data;
using Readsmart.Embedding;

namespace Readsmart.Search;

public enum SearchMode { Auto, Keyword, Semantic }

public sealed record SearchRequest
{
    public required string Query { get; init; }
    public SearchFilter Filter { get; init; } = SearchFilter.None;
    public SearchMode Mode { get; init; } = SearchMode.Auto;

    /// <summary><see cref="PassageKinds.Meta"/> stands for the document's own fields.</summary>
    public PassageKinds Kinds { get; init; } = PassageKinds.All;
    public int Offset { get; init; }
    public int Limit { get; init; } = 8;
    public int Snippets { get; init; } = 3;

    /// <summary>Overrides <see cref="SearchOptions.ExactBoost"/>, to compare the two.</summary>
    public double? ExactBoost { get; init; }
}

/// <summary>Matches sit between <see cref="Snippet.Open"/> and <see cref="Snippet.Close"/>.</summary>
public sealed record Snippet(string Kind, string Text, int? Passage)
{
    // Control characters: extraction strips them, so a document can't contain a fake mark.
    public const char Open = '\u0001';
    public const char Close = '\u0002';

    public string Marked(string open, string close) => Text.Replace(Open.ToString(), open).Replace(Close.ToString(), close);
}

public sealed record SearchHit(DocumentRow Document, string Match, double Score, IReadOnlyList<Snippet> Snippets);

public readonly record struct SearchTiming(TimeSpan Total, TimeSpan Keyword, TimeSpan Semantic);

public sealed record SearchResults(
    IReadOnlyList<SearchHit> Hits, int Total, int? NextOffset, bool SemanticSkipped, IReadOnlyList<LocationCount> Elsewhere, SearchTiming Timing);

/// <summary>
/// The one search, used by the MCP tools and the search page alike: BM25 and embeddings,
/// fused by rank and rolled up to documents.
/// </summary>
public sealed class SearchService(Database db, LibraryStore library, VectorIndex vectors, IEmbedder embedder, IOptions<ReadsmartOptions> options)
{
    /// <summary>Paging stops here. A search that needs result 200 needs better words.</summary>
    public const int MaxResults = 200;

    private const int PassagePool = 400;
    private const double RankConstant = 60;
    private const double TrigramWeight = 0.4;
    private const double PrefixWeight = 0.5;
    private const double HighlightBoost = 1.3;
    private const double OpenedPrior = 1.01;
    private const double HighlightedPrior = 1.015;

    private sealed class Candidate
    {
        public double Lexical;
        public bool Keyword;
        public bool PrefixOnly;
        public bool Semantic;
        public double Score;
        public Dictionary<long, double> Passages { get; } = [];
    }

    public SearchResults Search(string userId, SearchRequest request)
    {
        var started = Stopwatch.GetTimestamp();
        var results = Run(userId, request);
        if (results.Total > 0 || request.Filter.IsEmpty) return results;

        // Nothing under these filters. Say where the same words do match.
        var elsewhere = Run(userId, request with { Filter = SearchFilter.None, Offset = 0, Limit = 50, Snippets = 0 });
        return results with
        {
            Elsewhere = [.. elsewhere.Hits.GroupBy(h => h.Document.Location).Select(g => new LocationCount(g.Key, g.Count())).OrderByDescending(l => l.Documents)],
            Timing = results.Timing with { Total = Stopwatch.GetElapsedTime(started) },
        };
    }

    private SearchResults Run(string userId, SearchRequest request)
    {
        var started = Stopwatch.GetTimestamp();
        var query = QueryText.Parse(request.Query);
        var semantic = request.Mode != SearchMode.Keyword && embedder.Available && request.Query.Trim().Length > 0;
        var candidates = new Dictionary<int, Candidate>();

        if (request.Mode != SearchMode.Semantic && !query.IsEmpty) AddLexical(userId, query, request, candidates);
        var keywordDone = Stopwatch.GetTimestamp();
        // A quoted phrase is a demand for those words, which an embedding can't honour.
        if (semantic && (request.Mode == SearchMode.Semantic || query.Phrases.Count == 0)) AddSemantic(userId, request, candidates);
        var semanticDone = Stopwatch.GetTimestamp();

        var documents = library.Documents(userId, candidates.Keys);
        foreach (var (rid, candidate) in candidates)
        {
            if (!documents.TryGetValue(rid, out var document)) continue;
            if (document.FirstOpenedAt is not null) candidate.Score *= OpenedPrior;
            if (document.HighlightCount > 0) candidate.Score *= HighlightedPrior;
        }

        var ranked = candidates.Where(c => documents.ContainsKey(c.Key))
            .OrderByDescending(c => c.Value.Score).ThenByDescending(c => c.Key).Take(MaxResults).ToList();
        var page = ranked.Skip(request.Offset).Take(request.Limit).ToList();
        var snippets = request.Snippets == 0 ? [] : Snippets(userId, query, page, documents, request.Snippets);

        var hits = page.Select(c => new SearchHit(documents[c.Key],
            c.Value is { Keyword: true, Semantic: true } ? "both" : c.Value.Keyword ? "keyword" : "semantic",
            c.Value.Score, snippets.GetValueOrDefault(c.Key) ?? [])).ToList();
        var next = request.Offset + page.Count;
        return new SearchResults(hits, ranked.Count, next < ranked.Count ? next : null, request.Mode != SearchMode.Keyword && !embedder.Available, [],
            new SearchTiming(Stopwatch.GetElapsedTime(started), Stopwatch.GetElapsedTime(started, keywordDone), Stopwatch.GetElapsedTime(keywordDone, semanticDone)));
    }

    private static double Reciprocal(int rank) => 1 / (RankConstant + rank + 1);

    private static Candidate Get(Dictionary<int, Candidate> candidates, int rid)
    {
        if (!candidates.TryGetValue(rid, out var candidate)) candidates[rid] = candidate = new Candidate();
        return candidate;
    }

    // Lexical

    private void AddLexical(string userId, QueryText query, SearchRequest request, Dictionary<int, Candidate> candidates)
    {
        var found = Lexical(userId, query.Match(), request);
        if (found.Count < 5) MergeInto(found, Lexical(userId, query.Match(prefixes: true), request));

        var rank = 0;
        foreach (var (rid, match) in found.OrderByDescending(m => m.Value.Lexical).ThenByDescending(m => m.Key))
        {
            var candidate = Get(candidates, rid);
            candidate.Keyword = true;
            candidate.Score += Reciprocal(rank++) * (match.PrefixOnly ? PrefixWeight : 1);
            var position = 0;
            foreach (var (pid, _) in match.Passages.OrderByDescending(p => p.Value).ThenBy(p => p.Key))
            {
                candidate.Passages[pid] = candidate.Passages.GetValueOrDefault(pid) + Reciprocal(position++);
            }
        }

        if ((request.ExactBoost ?? options.Value.Search.ExactBoost) is > 0 and var boost && query.Exact() is { } exact)
        {
            AddExact(Lexical(userId, exact, request), boost, candidates);
        }

        if (query.Phrases.Count == 0 && (request.Kinds & PassageKinds.Meta) != 0) AddPartialNames(userId, query, request, candidates);
    }

    /// <summary>
    /// A third list to fuse: documents that hold the query word for word. BM25 can't see order,
    /// so a remembered line made of common words drowns without it.
    /// </summary>
    private static void AddExact(Dictionary<int, Candidate> found, double boost, Dictionary<int, Candidate> candidates)
    {
        var rank = 0;
        foreach (var (rid, match) in found.OrderByDescending(m => m.Value.Lexical).ThenByDescending(m => m.Key))
        {
            var candidate = Get(candidates, rid);
            candidate.Keyword = true;
            candidate.Score += boost * Reciprocal(rank++);
            foreach (var pid in match.Passages.Keys) candidate.Passages[pid] = candidate.Passages.GetValueOrDefault(pid) + Reciprocal(0);
        }
    }

    private static void MergeInto(Dictionary<int, Candidate> found, Dictionary<int, Candidate> more)
    {
        foreach (var (rid, candidate) in more)
        {
            // A prefix match only fills in below the exact ones.
            candidate.Lexical *= 0.1;
            candidate.PrefixOnly = true;
            found.TryAdd(rid, candidate);
        }
    }

    /// <summary>
    /// BM25 over the document's fields and over its passages. A document scores its fields
    /// plus its three best passages, each counting for less, so words spread through a long
    /// piece still add up.
    /// </summary>
    private Dictionary<int, Candidate> Lexical(string userId, string match, SearchRequest request) => db.Read(c =>
    {
        var found = new Dictionary<int, Candidate>();
        var where = request.Filter.ToSql(userId);

        if ((request.Kinds & PassageKinds.Meta) != 0)
        {
            // title, author, site, tags, summary, notes
            var rows = c.Query($"""
                SELECT d.rid, bm25(documents_fts, 10.0, 8.0, 4.0, 4.0, 2.0, 3.0) AS score
                FROM documents_fts JOIN documents d ON d.rid = documents_fts.rowid
                WHERE documents_fts MATCH $match AND {where.Text}
                ORDER BY score, d.rid LIMIT {PassagePool}
                """, r => (Rid: r.GetInt32(0), Score: -r.GetDouble(1)), [.. where.Args, ("$match", match)]);
            foreach (var (rid, score) in rows) Get(found, rid).Lexical += score;
        }

        var kinds = KindNames(request.Kinds);
        if (kinds.Count > 0)
        {
            var rows = c.Query($"""
                SELECT p.pid, p.rid, bm25(passages_fts, 1.0, 0.5) * CASE p.kind WHEN 'passage' THEN 1.0 ELSE {HighlightBoost} END AS score
                FROM passages_fts JOIN passages p ON p.pid = passages_fts.rowid JOIN documents d ON d.rid = p.rid
                WHERE passages_fts MATCH $match AND p.user_id = $u AND p.kind IN (SELECT value FROM json_each($kinds)) AND {where.Text}
                ORDER BY score, p.pid LIMIT {PassagePool}
                """, r => (Pid: r.GetInt64(0), Rid: r.GetInt32(1), Score: -r.GetDouble(2)),
                [.. where.Args, ("$match", match), ("$kinds", JsonSerializer.Serialize(kinds))]);
            foreach (var group in rows.GroupBy(r => r.Rid))
            {
                var candidate = Get(found, group.Key);
                var weight = 1.0;
                foreach (var (pid, _, score) in group.Take(3))
                {
                    candidate.Lexical += score * weight;
                    candidate.Passages[pid] = score;
                    weight /= 2;
                }
            }
        }

        return found;
    });

    private static List<string> KindNames(PassageKinds kinds) =>
        new[] { "passage", "highlight", "note" }.Where(k => (kinds & VectorIndex.Kind(k)) != 0).ToList();

    /// <summary>"Kris" for Kriss, "Tobas" for Tobias: misspelt or cut-short names and titles.</summary>
    private void AddPartialNames(string userId, QueryText query, SearchRequest request, Dictionary<int, Candidate> candidates)
    {
        if (query.TrigramMatch() is not { } match) return;

        var where = request.Filter.ToSql(userId);
        var close = db.Read(c => c.Query($"""
                SELECT d.rid, d.title || ' ' || d.author || ' ' || d.site || ' ' || d.tags_text
                FROM documents_tri JOIN documents d ON d.rid = documents_tri.rowid
                WHERE documents_tri MATCH $match AND {where.Text}
                ORDER BY bm25(documents_tri), d.rid LIMIT 100
                """, r => (Rid: r.GetInt32(0), Text: r.GetString(1)), [.. where.Args, ("$match", match)]))
            .Select(r => (r.Rid, Similarity: query.TrigramSimilarity(r.Text)))
            .Where(r => r.Similarity >= 0.6)
            .OrderByDescending(r => r.Similarity).ThenByDescending(r => r.Rid);

        var rank = 0;
        foreach (var (rid, _) in close)
        {
            var candidate = Get(candidates, rid);
            candidate.Keyword = true;
            candidate.Score += TrigramWeight * Reciprocal(rank++);
        }
    }

    // Semantic

    private void AddSemantic(string userId, SearchRequest request, Dictionary<int, Candidate> candidates)
    {
        var allowed = request.Filter.IsEmpty ? null : FilteredDocuments(userId, request.Filter);
        if (allowed is { Count: 0 }) return;

        var hits = vectors.Search(userId, embedder.EmbedQuery(request.Query), PassagePool, options.Value.Embedding.MinSimilarity, request.Kinds, allowed);
        var rank = 0;
        var perDocument = new Dictionary<int, int>();
        foreach (var hit in hits)
        {
            var position = perDocument.GetValueOrDefault(hit.Rid);
            perDocument[hit.Rid] = position + 1;
            var candidate = Get(candidates, hit.Rid);
            if (position == 0)
            {
                candidate.Semantic = true;
                candidate.Score += Reciprocal(rank++);
            }

            if (position < 3) candidate.Passages[hit.Pid] = candidate.Passages.GetValueOrDefault(hit.Pid) + Reciprocal(position);
        }
    }

    private HashSet<int> FilteredDocuments(string userId, SearchFilter filter) => db.Read(c =>
    {
        var where = filter.ToSql(userId);
        return c.Query($"SELECT d.rid FROM documents d WHERE {where.Text}", r => r.GetInt32(0), where.Args).ToHashSet();
    });

    /// <summary>Documents near this one, itself left out.</summary>
    public IReadOnlyList<(DocumentRow Document, float Similarity)> Similar(string userId, DocumentRow document, SearchFilter filter, int limit)
    {
        if (vectors.Centroid(userId, document.Rid) is not { } center) return [];

        var allowed = filter.IsEmpty ? null : FilteredDocuments(userId, filter);
        // The average of a document's three nearest passages: one stray paragraph on the same
        // topic doesn't make two documents alike.
        var near = vectors.Search(userId, center, 2000, 0, PassageKinds.Meta | PassageKinds.Passage, allowed)
            .Where(h => h.Rid != document.Rid)
            .GroupBy(h => h.Rid)
            .Select(g => (Rid: g.Key, Similarity: g.Take(3).Average(h => h.Similarity)))
            .OrderByDescending(d => d.Similarity).ThenByDescending(d => d.Rid)
            .Take(limit).ToList();
        var rows = library.Documents(userId, near.Select(n => n.Rid).ToList());
        return [.. near.Where(n => rows.ContainsKey(n.Rid)).Select(n => (rows[n.Rid], n.Similarity))];
    }

    /// <summary>Where one document matches: the panel beside the results.</summary>
    public IReadOnlyList<Snippet> Within(string userId, DocumentRow document, string text, int limit)
    {
        var query = QueryText.Parse(text);
        var candidate = new Candidate();
        if (!query.IsEmpty)
        {
            var matches = db.Read(c => c.Query("""
                SELECT p.pid FROM passages_fts JOIN passages p ON p.pid = passages_fts.rowid
                WHERE passages_fts MATCH $match AND p.user_id = $u AND p.rid = $rid
                ORDER BY bm25(passages_fts), p.pid LIMIT $limit
                """, r => r.GetInt64(0), ("$match", query.Match()), ("$u", userId), ("$rid", document.Rid), ("$limit", limit)));
            for (var i = 0; i < matches.Count; i++) candidate.Passages[matches[i]] = Reciprocal(i);
        }

        if (embedder.Available && query.Phrases.Count == 0)
        {
            var near = vectors.Search(userId, embedder.EmbedQuery(text), limit, options.Value.Embedding.MinSimilarity, PassageKinds.All, [document.Rid]);
            for (var i = 0; i < near.Count; i++) candidate.Passages[near[i].Pid] = candidate.Passages.GetValueOrDefault(near[i].Pid) + Reciprocal(i);
        }

        return Snippets(userId, query, [KeyValuePair.Create(document.Rid, candidate)], new() { [document.Rid] = document }, limit)[document.Rid];
    }

    // Snippets

    private const int SnippetLength = 200;
    private const int SnippetTokens = 32;

    private Dictionary<int, List<Snippet>> Snippets(string userId, QueryText query, List<KeyValuePair<int, Candidate>> page,
        Dictionary<int, DocumentRow> documents, int perDocument) => db.Read(c =>
    {
        var wanted = page.ToDictionary(p => p.Key,
            p => p.Value.Passages.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(perDocument + 2).Select(x => x.Key).ToList());
        var pids = JsonSerializer.Serialize(wanted.Values.SelectMany(p => p));

        var texts = c.Query("""
            SELECT pid, kind, ord, text, overlap FROM passages WHERE user_id = $u AND pid IN (SELECT value FROM json_each($pids))
            """, r => (Pid: r.GetInt64(0), Kind: r.GetString(1), Ord: r.GetInt32(2), Text: r.GetString(3), Overlap: r.GetInt32(4)),
            ("$u", userId), ("$pids", pids)).ToDictionary(t => t.Pid);

        var marked = new Dictionary<long, string>();
        var fields = new Dictionary<int, string>();
        if (!query.IsEmpty)
        {
            foreach (var prefixes in new[] { false, true })
            {
                var match = query.Match(prefixes);
                foreach (var (pid, text) in c.Query($"""
                    SELECT rowid, snippet(passages_fts, 0, char(1), char(2), '…', {SnippetTokens}) FROM passages_fts
                    WHERE passages_fts MATCH $match AND rowid IN (SELECT value FROM json_each($pids))
                    """, r => (r.GetInt64(0), r.GetString(1)), ("$match", match), ("$pids", pids)))
                {
                    if (text.Contains(Snippet.Open)) marked.TryAdd(pid, text);
                }

                foreach (var (rid, text) in c.Query($"""
                    SELECT rowid, snippet(documents_fts, 4, char(1), char(2), '…', {SnippetTokens}) FROM documents_fts
                    WHERE documents_fts MATCH $match AND rowid IN (SELECT value FROM json_each($rids))
                    """, r => (r.GetInt32(0), r.GetString(1)), ("$match", match), ("$rids", JsonSerializer.Serialize(wanted.Keys))))
                {
                    fields.TryAdd(rid, text);
                }
            }
        }

        var snippets = new Dictionary<int, List<Snippet>>();
        foreach (var (rid, order) in wanted)
        {
            var chosen = new List<Snippet>();
            foreach (var pid in order)
            {
                if (chosen.Count == perDocument) break;
                if (!texts.TryGetValue(pid, out var passage)) continue;
                // The title is already in the result; what a "meta" match adds is the summary.
                if (passage.Kind == "meta") continue;

                var text = Flatten(marked.GetValueOrDefault(pid) ?? Excerpt(passage.Text[passage.Overlap..], query));
                if (!Repeats(chosen, text)) chosen.Add(new Snippet(passage.Kind, text, passage.Kind == "passage" ? passage.Ord : null));
            }

            if (chosen.Count == 0 && documents.TryGetValue(rid, out var document) && document.Summary.Length > 0)
            {
                chosen.Add(new Snippet("summary", Flatten(fields.GetValueOrDefault(rid) ?? Excerpt(document.Summary, query)), null));
            }

            snippets[rid] = chosen;
        }

        return snippets;
    });

    private static string Bare(string text) => text.Replace(Snippet.Open.ToString(), "").Replace(Snippet.Close.ToString(), "").Trim('…', ' ');

    /// <summary>A highlight is also inside its passage; showing both wastes one of three.</summary>
    private static bool Repeats(List<Snippet> chosen, string text)
    {
        var bare = Bare(text);
        var probe = bare.Length > 60 ? bare.Substring(bare.Length / 2 - 30, 60) : bare;
        return chosen.Any(s =>
        {
            var other = Bare(s.Text);
            var otherProbe = other.Length > 60 ? other.Substring(other.Length / 2 - 30, 60) : other;
            return other.Contains(probe, StringComparison.Ordinal) || bare.Contains(otherProbe, StringComparison.Ordinal);
        });
    }

    private static string Flatten(string text)
    {
        var flat = new StringBuilder(text.Length);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (flat.Length > 0) flat.Append(' ');
            flat.Append(line.TrimStart('#', ' '));
        }

        return flat.ToString();
    }

    /// <summary>For a semantic match with none of the words: the stretch that shares the most with the query, or the start.</summary>
    private static string Excerpt(string text, QueryText query)
    {
        text = Flatten(text);
        if (text.Length <= SnippetLength) return text;

        var best = 0;
        var bestScore = 0;
        for (var start = 0; start < text.Length - SnippetLength / 2; start += SnippetLength / 2)
        {
            var window = text.AsSpan(start, Math.Min(SnippetLength, text.Length - start));
            var score = 0;
            foreach (var word in query.Words)
            {
                // The first few letters, so "refused" finds "refusal".
                if (window.Contains(word.AsSpan(0, Math.Min(word.Length, 5)), StringComparison.OrdinalIgnoreCase)) score++;
            }

            if (score > bestScore) (best, bestScore) = (start, score);
        }

        var from = best == 0 ? 0 : text.IndexOf(' ', best) + 1;
        var to = Math.Min(text.Length, from + SnippetLength);
        if (to < text.Length && text.LastIndexOf(' ', to, to - from) is var space && space > from) to = space;
        return (from > 0 ? "…" : "") + text[from..to].Trim() + (to < text.Length ? "…" : "");
    }
}
