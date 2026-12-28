using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Readsmart.Data;
using Readsmart.Embedding;
using Readsmart.Search;
using Readsmart.Sync;
using static Readsmart.Mcp.ToolSupport;

namespace Readsmart.Mcp;

[McpServerToolType]
public sealed partial class ReadTools(
    Caller caller, SearchService searcher, LibraryStore library, UserStore users, IndexStatus status,
    TimeProvider clock, ReadsmartOptions options, SearchLog searches, ILogger<ReadTools> logger)
{
    private const string LocationsHelp = "Reader locations: new (the Inbox), later, shortlist, archive, feed; readwise for highlights from outside Reader, such as Kindle; library for everything but the Feed. Leave out to include all of them, Feed too.";
    private const string DateHelp = "A date (2026-07-01) or an age (7d, 2w, 3m, 1y).";

    [McpServerTool(Name = "search", Title = "Search Readwise", ReadOnly = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(SearchResult))]
    [Description("Search everything saved in Readwise Reader, Library and Feed, plus highlights and notes, by full text and by meaning. Returns ranked documents with the matching snippets, and says what was searched. Use it whenever someone wants to find something they read, saved or highlighted.")]
    public Task<CallToolResult> Search(
        [Description("Words to look for, or a description of the gist (\"essay about lighthouse keepers and loneliness\"). Quote a phrase to require it exactly.")] string query,
        [Description(LocationsHelp)] string[]? locations = null,
        [Description("article, email, rss, pdf, epub, tweet or video.")] string[]? category = null,
        [Description("Documents must have every tag listed.")] string[]? tags = null,
        [Description("Part of the author's name.")] string? author = null,
        [Description("Part of the site's name or address.")] string? site = null,
        [Description("Saved on or after. " + DateHelp)] string? saved_after = null,
        [Description("Saved before. " + DateHelp)] string? saved_before = null,
        [Description("Published on or after. " + DateHelp)] string? published_after = null,
        [Description("Published before. " + DateHelp)] string? published_before = null,
        [Description("Last opened on or after. " + DateHelp)] string? opened_after = null,
        [Description("Last opened before. " + DateHelp)] string? opened_before = null,
        [Description("true for documents they have opened, false for ones they never did.")] bool? opened = null,
        [Description("true for documents with highlights.")] bool? has_highlights = null,
        [Description("What to match: document (title, author, summary, tags), passage (full text), highlight (highlights and notes). All by default.")] string[]? kinds = null,
        [Description("auto matches words and meaning; keyword or semantic use only one.")] string mode = "auto",
        [Description("Documents to return, 1 to 25.")] int limit = 8,
        [Description("next_cursor from the previous page, with the same other arguments.")] string? cursor = null,
        [Description("concise, or full for every field.")] string detail = "concise",
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var user = await caller.ConnectedAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(query)) throw new ToolException("query is empty. To list documents by filter alone, use browse.");
            if (query.Length > 1000) throw new ToolException("query is over 1,000 characters. A sentence or a few words works best.");

            var filter = Filter(locations, category, tags, author, site, saved_after, saved_before, published_after, published_before, opened_after, opened_before, opened, has_highlights);
            var request = new SearchRequest
            {
                Query = query,
                Filter = filter,
                Mode = mode.ToLowerInvariant() switch
                {
                    "auto" => SearchMode.Auto,
                    "keyword" => SearchMode.Keyword,
                    "semantic" => SearchMode.Semantic,
                    _ => throw new ToolException($"mode is \"{mode}\". Use auto, keyword or semantic."),
                },
                Kinds = Kinds(kinds),
                Limit = Math.Clamp(limit, 1, 25),
            };
            // The raw arguments, not the parsed filter: "7d" means a moment later on the next page.
            var fingerprint = string.Join('\u001f', "search", query, mode, string.Join(',', kinds ?? []), string.Join(',', locations ?? []),
                string.Join(',', category ?? []), string.Join(',', tags ?? []), author, site, saved_after, saved_before, published_after,
                published_before, opened_after, opened_before, opened, has_highlights);
            request = request with { Offset = Offset(cursor, fingerprint) };

            var found = searcher.Search(user.Id, request);
            searches.Record(user, "mcp", request, found);
            var state = status.For(user);
            var searched = Scope(state, filter, library.CountByLocation(user.Id, filter).Sum(l => l.Documents), found.SemanticSkipped);
            var full = Full(detail);
            var result = new SearchResult
            {
                Searched = searched,
                Total = found.Total,
                Results = [.. found.Hits.Select(h => new SearchHitResult(Describe(h.Document, full), h.Match,
                    [.. h.Snippets.Select(s => new SnippetResult { Kind = s.Kind, Text = s.Marked("**", "**"), Passage = s.Passage })]))],
                NextCursor = found.NextOffset is { } next ? Cursor(next, fingerprint) : null,
                NearMatches = found.Elsewhere.Count == 0 ? null : [.. found.Elsewhere.Select(l => new NearMatches { Location = l.Location, Documents = l.Documents })],
            };
            return Ok(result, Render(result, request.Offset), result.Results);
        });

    private static string Render(SearchResult result, int offset)
    {
        var text = new StringBuilder(Header(result.Searched)).AppendLine();
        if (result.Results.Count == 0)
        {
            text.Append("No matches");
            if (result.NearMatches is { Count: > 0 } near)
            {
                text.Append(" under these filters; without them there are near matches: ")
                    .AppendJoin(", ", near.Select(n => $"{n.Documents} in {Locations.Label(n.Location)}")).Append('.');
            }
            else
            {
                text.Append(result.Searched.Filters is null ? ". Try other words, or describe the gist." : " with or without these filters. Try other words, or describe the gist.");
            }

            return text.ToString();
        }

        text.AppendLine($"{result.Total} matched; showing {offset + 1} to {offset + result.Results.Count}.");
        for (var i = 0; i < result.Results.Count; i++)
        {
            var hit = result.Results[i];
            text.AppendLine().AppendLine($"{offset + i + 1}. {Line(hit)}").AppendLine($"   matched by {(hit.Match == "both" ? "keyword and meaning" : hit.Match == "semantic" ? "meaning" : "keyword")}");
            AppendFull(text, hit);
            foreach (var snippet in hit.Snippets)
            {
                text.AppendLine($"   - [{snippet.Kind}{(snippet.Passage is { } p ? $" {p}" : "")}] {snippet.Text}");
            }
        }

        if (result.NextCursor is { } cursor) text.AppendLine().Append($"More: cursor \"{cursor}\"");
        return text.ToString();
    }

    private static void AppendFull(StringBuilder text, DocumentResult d)
    {
        if (d.PublishedAt is not null) text.AppendLine($"   published {d.PublishedAt}");
        if (d.WordCount is not null) text.AppendLine($"   {d.WordCount:N0} words{(d.ReadingTime is null ? "" : $", {d.ReadingTime}")}");
        if (d.Tags is not null) text.AppendLine($"   tags: {string.Join(", ", d.Tags)}");
        if (d.SourceUrl is not null) text.AppendLine($"   original: {d.SourceUrl}");
        if (d.Summary is not null) text.AppendLine($"   summary: {d.Summary}");
        if (d.DocumentNote is not null) text.AppendLine($"   their note: {d.DocumentNote}");
    }

    [McpServerTool(Name = "get_document", Title = "Read a Readwise document", ReadOnly = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(DocumentDetail))]
    [Description("Read one Readwise Reader document: its details, highlights and notes, and its full text a few passages at a time. Use it after search to read around a match or to quote accurately.")]
    public Task<CallToolResult> GetDocument(
        [Description("The document's ID from another tool, or its Reader link.")] string id,
        [Description("text for the text, outline for just the headings with their passage numbers, highlights for just highlights and notes.")] string part = "text",
        [Description("Where to start reading. Use a snippet's passage number, an outline entry, or next from the last call.")] int from_passage = 1,
        [Description("Roughly how much to return, 500 to 20,000 tokens.")] int max_tokens = 4000,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var user = await caller.ConnectedAsync(cancellationToken);
            var document = Find(user.Id, id);
            var state = status.For(user);
            var budget = Math.Clamp(max_tokens, 500, 20_000);
            var detail = new DocumentDetail
            {
                Document = Describe(document, full: true),
                PassageCount = document.PassageCount,
                Freshness = state.Freshness,
                Warning = state.Warning,
            };

            detail = part.ToLowerInvariant() switch
            {
                "outline" => detail with { Outline = Outline(user.Id, document) },
                "highlights" => WithHighlights(detail, user.Id, document, budget),
                // Highlights come with the first page only, and take at most a third of it.
                "text" => WithText(from_passage <= 1 ? WithHighlights(detail, user.Id, document, budget / 3) : detail, user.Id, document, from_passage, budget),
                _ => throw new ToolException($"part is \"{part}\". Use text, outline or highlights."),
            };
            return Ok(detail, Render(detail), [detail.Document]);
        });

    private DocumentRow Find(string userId, string id)
    {
        var wanted = DocumentId(id);
        if (library.Document(userId, wanted) is { } document) return document;
        // Search results carry document IDs, but a highlight's link is easy to paste.
        if (library.DocumentOfAnnotation(userId, wanted) is { } parent) return library.Document(userId, parent)!;
        throw new ToolException($"No document \"{wanted}\" in this person's Readwise index. Use the id from search or browse. If it was saved in the last few minutes, it may not have synced yet.");
    }

    private DocumentDetail WithText(DocumentDetail detail, string userId, DocumentRow document, int from, int budget)
    {
        if (document.PassageCount == 0) return detail;
        from = Math.Max(1, from);
        if (from > document.PassageCount) throw new ToolException($"from_passage is {from}, but this document has {document.PassageCount} passages.");

        var text = new StringBuilder();
        var left = budget - (detail.Highlights?.Sum(h => Chunker.EstimateTokens(h.Text)) ?? 0);
        var last = from - 1;
        foreach (var passage in library.Passages(userId, document.Rid, from, 100))
        {
            if (last >= from && passage.Tokens > left) break;
            // Each passage repeats the end of the one before, which reads badly in sequence.
            var fresh = last >= from ? passage.Text[passage.Overlap..] : passage.Text;
            if (text.Length > 0) text.Append("\n\n");
            text.Append(fresh);
            left -= passage.Tokens;
            last = passage.Ord;
        }

        return detail with
        {
            FromPassage = from,
            ToPassage = last,
            Text = text.ToString(),
            Next = last < document.PassageCount ? last + 1 : null,
        };
    }

    private DocumentDetail WithHighlights(DocumentDetail detail, string userId, DocumentRow document, int budget)
    {
        var shown = new List<HighlightResult>();
        var all = library.Annotations(userId, document.Rid);
        foreach (var a in all)
        {
            var size = Chunker.EstimateTokens(a.Text) + Chunker.EstimateTokens(a.Note);
            if (shown.Count > 0 && size > budget) break;
            budget -= size;
            shown.Add(new HighlightResult
            {
                Id = a.Id,
                Text = a.Text,
                Note = Some(a.Note),
                Tags = a.Tags.Count > 0 ? a.Tags : null,
                HighlightedAt = Day(a.CreatedAt),
            });
        }

        return shown.Count == 0 ? detail : detail with { Highlights = shown, HighlightsOmitted = all.Count > shown.Count ? all.Count - shown.Count : null };
    }

    [GeneratedRegex(@"^(#{1,6}) (.+)$", RegexOptions.Multiline)]
    private static partial Regex HeadingLine();

    private List<OutlineEntry> Outline(string userId, DocumentRow document) =>
        [.. library.Passages(userId, document.Rid, 1, 5000).SelectMany(p => HeadingLine().Matches(p.Text[p.Overlap..])
            .Select(m => new OutlineEntry { Passage = p.Ord, Level = m.Groups[1].Length, Heading = m.Groups[2].Value }))];

    private static string Render(DocumentDetail detail)
    {
        var text = new StringBuilder(Line(detail.Document)).AppendLine();
        AppendFull(text, detail.Document);
        if (detail.Warning is { } warning) text.AppendLine($"Note: {warning}");

        if (detail.Highlights is { } highlights)
        {
            text.AppendLine().AppendLine("Highlights:");
            foreach (var h in highlights)
            {
                text.AppendLine($"- {(h.Text.Length > 0 ? $"\"{h.Text}\"" : "(note)")}{(h.Note is null ? "" : $" [their note: {h.Note}]")}");
            }

            if (detail.HighlightsOmitted is { } omitted) text.AppendLine($"({omitted} more: part \"highlights\" with a larger max_tokens)");
        }

        if (detail.Outline is { } outline)
        {
            text.AppendLine().AppendLine(outline.Count == 0 ? $"No headings. {detail.PassageCount} passages." : $"Outline ({detail.PassageCount} passages):");
            foreach (var entry in outline) text.AppendLine($"{new string(' ', (entry.Level - 1) * 2)}- {entry.Heading} (passage {entry.Passage})");
        }

        if (detail.Text is { } body)
        {
            text.AppendLine().AppendLine($"Text, passages {detail.FromPassage} to {detail.ToPassage} of {detail.PassageCount}:").AppendLine().AppendLine(body);
            text.AppendLine().Append(detail.Next is { } next ? $"Continues: from_passage {next}" : "End of document.");
        }
        else if (detail is { PassageCount: 0, Outline: null, Highlights: null })
        {
            text.AppendLine().Append("Readwise has no text for this document.");
        }

        return text.ToString();
    }

    [McpServerTool(Name = "browse", Title = "Browse Readwise", ReadOnly = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(BrowseResult))]
    [Description("List documents in Readwise Reader by filter, newest first, with no search words: \"what did I save this week\", \"unread in Later\", \"finished last month\". One line per document. To find something by its content, use search.")]
    public Task<CallToolResult> Browse(
        [Description(LocationsHelp)] string[]? locations = null,
        [Description("article, email, rss, pdf, epub, tweet or video.")] string[]? category = null,
        [Description("Documents must have every tag listed.")] string[]? tags = null,
        [Description("Part of the author's name.")] string? author = null,
        [Description("Part of the site's name or address.")] string? site = null,
        [Description("Saved on or after. " + DateHelp)] string? saved_after = null,
        [Description("Saved before. " + DateHelp)] string? saved_before = null,
        [Description("Published on or after. " + DateHelp)] string? published_after = null,
        [Description("Published before. " + DateHelp)] string? published_before = null,
        [Description("Last opened on or after. " + DateHelp)] string? opened_after = null,
        [Description("Last opened before. " + DateHelp)] string? opened_before = null,
        [Description("false for unread: never opened.")] bool? opened = null,
        [Description("true for read to the end, false for not.")] bool? finished = null,
        [Description("true for documents with highlights.")] bool? has_highlights = null,
        [Description("saved, opened or published.")] string sort = "saved",
        [Description("newest or oldest first.")] string order = "newest",
        [Description("Documents to return, 1 to 100.")] int limit = 25,
        [Description("next_cursor from the previous page, with the same other arguments.")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var user = await caller.ConnectedAsync(cancellationToken);
            var filter = Filter(locations, category, tags, author, site, saved_after, saved_before, published_after, published_before, opened_after, opened_before, opened, has_highlights) with { Finished = finished };
            if (sort is not ("saved" or "opened" or "published")) throw new ToolException($"sort is \"{sort}\". Use saved, opened or published.");
            if (order is not ("newest" or "oldest")) throw new ToolException($"order is \"{order}\". Use newest or oldest.");

            var fingerprint = string.Join('\u001f', "browse", string.Join(',', locations ?? []), string.Join(',', category ?? []),
                string.Join(',', tags ?? []), author, site, saved_after, saved_before, published_after, published_before, opened_after,
                opened_before, opened, finished, has_highlights, sort, order);
            var offset = Offset(cursor, fingerprint);
            var (rows, total) = library.Browse(user.Id, filter, sort, order == "newest", offset, Math.Clamp(limit, 1, 100));
            var next = offset + rows.Count;
            var result = new BrowseResult
            {
                Searched = Scope(status.For(user), filter, total) with { Warning = status.For(user).Warning },
                Total = total,
                Results = [.. rows.Select(r => Describe(r, full: false))],
                NextCursor = next < total && rows.Count > 0 ? Cursor(next, fingerprint) : null,
            };

            var text = new StringBuilder(Header(result.Searched).Replace("Searched ", "Listed ", StringComparison.Ordinal)).AppendLine();
            text.AppendLine(rows.Count == 0 ? "Nothing matches these filters." : $"Showing {offset + 1} to {next}.").AppendLine();
            foreach (var d in result.Results)
            {
                var date = sort switch { "opened" => d.LastOpenedAt, "published" => Day(rows.First(r => r.Id == d.Id).PublishedAt), _ => d.SavedAt };
                text.AppendLine($"- {date ?? "no date"} · {(d.Title.Length > 0 ? d.Title : "(untitled)")} · {d.Author ?? d.Site ?? "unknown"} · {Locations.Label(d.Location)}"
                    + $"{(d.ReadingProgress > 0 ? $" · {Math.Round(d.ReadingProgress * 100)}% read" : "")} · {d.ReaderUrl} (id {d.Id})");
            }

            if (result.NextCursor is { } more) text.AppendLine().Append($"More: cursor \"{more}\"");
            return Ok(result, text.ToString());
        });

    [McpServerTool(Name = "find_similar", Title = "Find similar in Readwise", ReadOnly = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(SimilarResult))]
    [Description("Find documents in Readwise Reader close in meaning to one you already have. Use it for \"more like this\" and to find duplicates.")]
    public Task<CallToolResult> FindSimilar(
        [Description("The document's ID from another tool, or its Reader link.")] string id,
        [Description(LocationsHelp)] string[]? locations = null,
        [Description("Documents to return, 1 to 25.")] int limit = 8,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var user = await caller.ConnectedAsync(cancellationToken);
            var state = status.For(user);
            if (!state.Embedding.Enabled) throw new ToolException("This server has no embedding model, so find_similar isn't available. Use search with the document's main terms.");

            var document = Find(user.Id, id);
            var filter = new SearchFilter { Locations = LocationList(locations) };
            var near = searcher.Similar(user.Id, document, filter, Math.Clamp(limit, 1, 25));
            if (near.Count == 0 && !state.Embedding.Complete)
            {
                throw new ToolException($"This document hasn't been embedded yet ({state.Embedding.Percent}% done overall). Try again later, or use search with its main terms.");
            }

            var result = new SimilarResult
            {
                Searched = Scope(state, filter, library.CountByLocation(user.Id, filter).Sum(l => l.Documents)),
                Document = Describe(document, full: false),
                Results = [.. near.Select(n => new SimilarDocument(Describe(n.Document, full: false), Math.Round(n.Similarity, 3)))],
            };
            var text = new StringBuilder(Header(result.Searched)).AppendLine().AppendLine($"Closest to \"{document.Title}\":");
            foreach (var d in result.Results) text.AppendLine().AppendLine($"- {Line(d)}").AppendLine($"   similarity {d.Similarity:0.00}");
            return Ok(result, text.ToString(), result.Results);
        });

    [McpServerTool(Name = "index_status", Title = "Readwise index status", ReadOnly = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(StatusResult))]
    [Description("Check the Readwise search index: when it last synced, how many documents it holds in each location, embedding progress with time left, and whether the Readwise token still works. Use it when results look old or incomplete.")]
    public Task<CallToolResult> Status(CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var user = await caller.ConnectedAsync(cancellationToken);
            var state = status.For(user);
            var embedding = state.Embedding;
            var result = new StatusResult
            {
                ReadwiseToken = user.TokenState == TokenState.Ok ? "connected" : "rejected",
                Documents = state.Documents,
                DocumentsByLocation = state.Locations.ToDictionary(l => l.Location.Length == 0 ? "unfiled" : l.Location, l => l.Documents),
                Highlights = library.CountHighlights(user.Id),
                Freshness = state.Freshness,
                LastSyncedAt = user.LastSyncAt?.ToString("u"),
                LastDeletionSweepAt = user.LastSweepAt?.ToString("u"),
                Syncing = state.Syncing,
                Import = Import(state),
                Embeddings = new EmbeddingStatus
                {
                    Enabled = embedding.Enabled,
                    PassagesDone = embedding.Done,
                    PassagesTotal = embedding.Total,
                    Percent = embedding.Percent,
                    Eta = embedding.Remaining is { } left ? IndexState.Duration(left) : null,
                },
                LastError = user.LastError,
                LastErrorAt = user.LastErrorAt?.ToString("u"),
                Warning = state.Warning,
                SettingsUrl = options.SettingsUrl,
            };

            var text = new StringBuilder()
                .AppendLine($"{result.Documents:N0} documents and {result.Highlights:N0} highlights, {result.Freshness}{(result.Syncing ? ", syncing now" : "")}.")
                .AppendLine("By location: " + (state.Locations.Count == 0 ? "none yet" : string.Join(", ", state.Locations.Select(l => $"{Locations.Label(l.Location)} {l.Documents:N0}"))));
            if (result.Import is { } import) text.AppendLine(import);
            text.AppendLine(!embedding.Enabled ? "Semantic search: not available on this server."
                : embedding.Complete ? $"Semantic search: ready ({embedding.Total:N0} passages)."
                : $"Semantic search: {embedding.Percent}% embedded ({embedding.Done:N0} of {embedding.Total:N0} passages){(result.Embeddings.Eta is { } eta ? $", {eta} left" : "")}.");
            text.AppendLine($"Readwise token: {result.ReadwiseToken}.");
            if (result.LastError is { } error) text.AppendLine($"Last error ({result.LastErrorAt}): {error}");
            if (result.Warning is { } warning) text.AppendLine($"Note: {warning}");
            text.Append($"Settings: {result.SettingsUrl}");
            return Ok(result, text.ToString());
        });

    public static string? Import(IndexState state) => state.User switch
    {
        { Backfill: BackfillState.Documents, BackfillTotal: { } total and > 0 } =>
            $"Importing: {state.Documents:N0} documents so far; Readwise lists {total:N0} items, highlights included.",
        { Backfill: BackfillState.Documents } => "Importing documents.",
        { Backfill: BackfillState.Highlights } => "Importing highlights from outside Reader.",
        _ => null,
    };

    // Arguments

    private SearchFilter Filter(string[]? locations, string[]? category, string[]? tags, string? author, string? site, string? saved_after,
        string? saved_before, string? published_after, string? published_before, string? opened_after, string? opened_before, bool? opened, bool? has_highlights)
    {
        var now = clock.GetUtcNow();
        return new SearchFilter
        {
            Locations = LocationList(locations),
            Categories = CategoryList(category),
            Tags = [.. (tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t))],
            Author = author,
            Site = site,
            SavedAfter = Date(saved_after, nameof(saved_after), now),
            SavedBefore = Date(saved_before, nameof(saved_before), now),
            PublishedAfter = Date(published_after, nameof(published_after), now),
            PublishedBefore = Date(published_before, nameof(published_before), now),
            OpenedAfter = Date(opened_after, nameof(opened_after), now),
            OpenedBefore = Date(opened_before, nameof(opened_before), now),
            Opened = opened,
            HasHighlights = has_highlights,
        };
    }

    private static PassageKinds Kinds(string[]? kinds) => kinds is not { Length: > 0 } ? PassageKinds.All
        : kinds.Aggregate(PassageKinds.None, (all, kind) => all | kind.Trim().ToLowerInvariant() switch
        {
            "document" => PassageKinds.Meta,
            "passage" => PassageKinds.Passage,
            "highlight" => PassageKinds.Highlight | PassageKinds.Note,
            _ => throw new ToolException($"\"{kind}\" isn't a kind. Use document, passage or highlight."),
        });

    private static bool Full(string detail) => detail.ToLowerInvariant() switch
    {
        "concise" => false,
        "full" => true,
        _ => throw new ToolException($"detail is \"{detail}\". Use concise or full."),
    };
}
