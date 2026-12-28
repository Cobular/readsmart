using System.ComponentModel;
using System.Net;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Readsmart.Data;
using Readsmart.Readwise;
using Readsmart.Search;
using Readsmart.Sync;
using static Readsmart.Mcp.ToolSupport;

namespace Readsmart.Mcp;

[Description("Which documents to change. The same filters as browse, and at least one is required.")]
public sealed record UpdateFilter
{
    [Description("new, later, shortlist, archive, feed, or library for everything but the Feed.")] public string[]? Locations { get; init; }
    [Description("article, email, rss, pdf, epub, tweet or video.")] public string[]? Category { get; init; }
    [Description("Documents must have every tag listed.")] public string[]? Tags { get; init; }
    [Description("Part of the author's name.")] public string? Author { get; init; }
    [Description("Part of the site's name or address.")] public string? Site { get; init; }
    [Description("A date (2026-07-01) or an age (7d, 2w, 3m, 1y).")] public string? SavedAfter { get; init; }
    public string? SavedBefore { get; init; }
    public string? PublishedAfter { get; init; }
    public string? PublishedBefore { get; init; }
    public string? OpenedAfter { get; init; }
    public string? OpenedBefore { get; init; }
    [Description("false for never opened.")] public bool? Opened { get; init; }
    [Description("true for read to the end.")] public bool? Finished { get; init; }
    public bool? HasHighlights { get; init; }
}

/// <summary>Every write goes to Readwise first. The index changes only after Readwise accepts it.</summary>
[McpServerToolType]
public sealed class WriteTools(
    Caller caller, LibraryStore library, UserStore users, ReadwiseClient readwise, SyncEngine engine, SyncWorker worker,
    IndexStatus status, TimeProvider clock, ILogger<WriteTools> logger)
{
    /// <summary>Ten bulk requests, half a minute's allowance.</summary>
    private const int MaxDocuments = 500;
    private const int Shown = 50;

    [McpServerTool(Name = "update_documents", Title = "Update Readwise documents", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(UpdateResult))]
    [Description("Change documents in Readwise Reader: move them between locations, edit tags, set the document note, mark seen or unseen, or set reading progress. Name documents by ID, or select them with a filter (\"archive my finished Feed items\"). A filter previews by default and changes nothing until you call again with dry_run false.")]
    public Task<CallToolResult> UpdateDocuments(
        [Description("IDs or Reader links of the documents to change. Give this or filter, not both.")] string[]? ids = null,
        [Description("Selects the documents to change, instead of ids.")] UpdateFilter? filter = null,
        [Description("Move to new (the Inbox), later, archive or feed. Readwise's API can't move documents to the Shortlist.")] string? location = null,
        [Description("Tags to add, keeping the others.")] string[]? add_tags = null,
        [Description("Tags to remove.")] string[]? remove_tags = null,
        [Description("Replaces the document note. An empty string clears it. Only with a single ID.")] string? note = null,
        [Description("true marks as opened, false as never opened.")] bool? seen = null,
        [Description("0 to 1. Not supported for PDFs.")] double? reading_progress = null,
        [Description("true previews without changing anything. Defaults to true with filter and false with ids.")] bool? dry_run = null,
        [Description("With a filter and dry_run false: the changed count from the preview. If the number differs now, nothing is changed.")] int? expected_count = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var (user, token) = await caller.WithTokenAsync(cancellationToken);
            if ((ids is { Length: > 0 }) == (filter is not null)) throw new ToolException("Give either ids or filter: one of them, not both.");

            var target = location is null ? null : Locations.Normalize(location);
            if (target == "shortlist") throw new ToolException("Readwise's API can't move documents to the Shortlist; its update call takes only new, later, archive or feed. The person can do it in Reader.");
            if (target is not null && !Locations.Writable.Contains(target)) throw new ToolException($"location is \"{location}\". Use {string.Join(", ", Locations.Writable)}.");
            if (reading_progress is < 0 or > 1) throw new ToolException("reading_progress runs from 0 to 1.");
            if (note is not null && ids is not { Length: 1 }) throw new ToolException("note replaces a document's whole note, so it takes exactly one ID.");

            var adding = Clean(add_tags);
            var removing = Clean(remove_tags);
            if (target is null && adding.Count == 0 && removing.Count == 0 && note is null && seen is null && reading_progress is null)
            {
                throw new ToolException("Nothing to change. Give at least one of location, add_tags, remove_tags, note, seen or reading_progress.");
            }

            var preview = dry_run ?? filter is not null;

            // Readwise replaces a document's whole tag list, so adding to an old copy would
            // drop a tag added in Reader a minute ago.
            if (!preview && (adding.Count > 0 || removing.Count > 0)) await engine.CatchUpAsync(user, token, cancellationToken);

            var documents = filter is null ? ByIds(user.Id, ids!) : ByFilter(user.Id, filter);
            if (documents.Count > MaxDocuments)
            {
                throw new ToolException($"That selects {documents.Count:N0} documents, and one call changes at most {MaxDocuments}. Narrow the filter, for example with saved_before.");
            }

            var plan = documents.Select(d => Plan(d, target, adding, removing, note, seen, reading_progress)).ToList();
            var changing = plan.Where(p => !p.Patch.IsEmpty).ToList();
            if (!preview && filter is not null && expected_count is { } expected && expected != changing.Count)
            {
                throw new ToolException($"The preview counted {expected}, but {changing.Count} documents match now, so nothing was changed. Preview again.");
            }

            var errors = preview ? [] : await ApplyAsync(user.Id, token, changing, cancellationToken);
            var result = new UpdateResult
            {
                DryRun = preview,
                Matched = documents.Count,
                Changed = changing.Count - errors.Count,
                Failed = errors.Count,
                Documents = [.. changing.OrderByDescending(p => errors.ContainsKey(p.Document.Id)).Take(Shown).Select(p => new UpdateItem
                {
                    Id = p.Document.Id, Title = p.Document.Title, Changes = p.Changes, Error = errors.GetValueOrDefault(p.Document.Id),
                })],
                Freshness = status.For(user.Id)?.Freshness,
            };
            return Ok(result, Render(result, filter is not null)) is var answer && errors.Count > 0 && result.Changed == 0
                ? new CallToolResult { IsError = true, Content = answer.Content, StructuredContent = answer.StructuredContent }
                : answer;
        });

    private sealed record Planned(DocumentRow Document, DocumentPatch Patch, List<string> Changes, IReadOnlyList<string>? Tags);

    /// <summary>Only what differs, so repeating a call changes nothing.</summary>
    private static Planned Plan(DocumentRow d, string? location, List<string> adding, List<string> removing, string? note, bool? seen, double? progress)
    {
        var changes = new List<string>();
        var patch = new DocumentPatch();

        if (location is not null && location != d.Location)
        {
            patch = patch with { Location = location };
            changes.Add($"location: {d.Location} -> {location}");
        }

        var tags = d.Tags.Where(t => !removing.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        tags.AddRange(adding.Where(t => !tags.Contains(t, StringComparer.OrdinalIgnoreCase)));
        var tagsChanged = !tags.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(d.Tags);
        if (tagsChanged)
        {
            patch = patch with { Tags = tags };
            changes.Add($"tags: [{string.Join(", ", d.Tags)}] -> [{string.Join(", ", tags)}]");
        }

        if (note is not null && note.Trim() != d.Notes)
        {
            patch = patch with { Notes = note.Trim() };
            changes.Add(note.Trim().Length == 0 ? "note cleared" : d.Notes.Length == 0 ? "note added" : "note replaced");
        }

        if (seen is { } wanted && wanted != d.FirstOpenedAt is not null)
        {
            patch = patch with { Seen = wanted };
            changes.Add(wanted ? "marked seen" : "marked unseen");
        }

        if (progress is { } p && Math.Abs(p - d.ReadingProgress) > 0.001)
        {
            patch = patch with { ReadingProgress = p };
            changes.Add($"reading progress: {d.ReadingProgress:0%} -> {p:0%}");
        }

        return new Planned(d, patch, changes, tagsChanged ? tags : null);
    }

    /// <summary>Applies the plan, 50 at a time, and mirrors each success. Returns what Readwise refused.</summary>
    private async Task<Dictionary<string, string>> ApplyAsync(string userId, string token, List<Planned> plan, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        if (plan.Count == 1)
        {
            await readwise.UpdateAsync(token, plan[0].Document.Id, plan[0].Patch, ct);
            await MirrorAsync(userId, plan[0]);
            return errors;
        }

        var batches = plan.Chunk(50).ToList();
        for (var i = 0; i < batches.Count; i++)
        {
            List<BulkResult> results;
            try
            {
                results = await readwise.BulkUpdateAsync(token, [.. batches[i].Select(p => (p.Document.Id, p.Patch))], ct);
            }
            catch (Exception e) when (i > 0 && e is ReadwiseException or HttpRequestException)
            {
                // Earlier batches went through. Report the rest as failed rather than losing the count.
                foreach (var p in batches.Skip(i).SelectMany(b => b)) errors[p.Document.Id] = e is ReadwiseException ? e.Message : "Readwise couldn't be reached.";
                break;
            }

            var byId = results.ToDictionary(r => r.Id);
            foreach (var planned in batches[i])
            {
                if (byId.TryGetValue(planned.Document.Id, out var result) && result.Success) await MirrorAsync(userId, planned);
                else errors[planned.Document.Id] = result?.Error ?? "Readwise didn't confirm this one.";
            }
        }

        return errors;
    }

    // Not cancellable: Readwise already has the change, and the mirror has to match.
    private Task MirrorAsync(string userId, Planned p) =>
        library.ApplyPatchAsync(userId, p.Document.Id, p.Patch.Location, p.Tags, p.Patch.Notes, p.Patch.Seen, p.Patch.ReadingProgress);

    private List<DocumentRow> ByIds(string userId, string[] ids)
    {
        var documents = new List<DocumentRow>();
        foreach (var id in ids.Select(DocumentId).Distinct())
        {
            var document = library.Document(userId, id) ?? throw new ToolException(library.DocumentOfAnnotation(userId, id) is { } parent
                ? $"\"{id}\" is a highlight, not a document. Its document is \"{parent}\"."
                : $"No document \"{id}\" in this person's Readwise index, so nothing was changed. Use the id from search or browse.");
            if (document.Source != "reader") throw new ToolException($"\"{document.Title}\" comes from outside Reader, and Readwise's API can't update it.");
            documents.Add(document);
        }

        return documents;
    }

    private List<DocumentRow> ByFilter(string userId, UpdateFilter f)
    {
        var now = clock.GetUtcNow();
        var filter = new SearchFilter
        {
            Locations = LocationList(f.Locations),
            Categories = CategoryList(f.Category),
            Tags = [.. (f.Tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t))],
            Author = f.Author,
            Site = f.Site,
            SavedAfter = Date(f.SavedAfter, "saved_after", now),
            SavedBefore = Date(f.SavedBefore, "saved_before", now),
            PublishedAfter = Date(f.PublishedAfter, "published_after", now),
            PublishedBefore = Date(f.PublishedBefore, "published_before", now),
            OpenedAfter = Date(f.OpenedAfter, "opened_after", now),
            OpenedBefore = Date(f.OpenedBefore, "opened_before", now),
            Opened = f.Opened,
            Finished = f.Finished,
            HasHighlights = f.HasHighlights,
        };
        if (filter.IsEmpty) throw new ToolException("The filter is empty, which would select everything. Add at least one condition.");
        if (filter.Locations.Count == 0) filter = filter with { Locations = Locations.Reader };
        return [.. library.Browse(userId, filter, "saved", descending: true, 0, MaxDocuments + 1).Rows.Where(d => d.Source == "reader")];
    }

    private static List<string> Clean(string[]? tags) =>
        [.. (tags ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static string Render(UpdateResult r, bool filtered)
    {
        var text = new StringBuilder();
        if (r.DryRun)
        {
            text.AppendLine(r.Changed == 0 ? $"Preview: {r.Matched} matched, and none need changing." : $"Preview, nothing changed yet: {r.Changed} of {r.Matched} matched documents would change.");
        }
        else
        {
            text.AppendLine($"Changed {r.Changed} of {r.Matched} documents in Readwise{(r.Failed > 0 ? $"; {r.Failed} failed" : "")}.");
        }

        foreach (var d in r.Documents) text.AppendLine($"- {(d.Title.Length > 0 ? d.Title : d.Id)}: {(d.Error is { } e ? $"FAILED, {e}" : string.Join("; ", d.Changes))}");
        var listed = r.Changed + r.Failed;
        if (listed > r.Documents.Count) text.AppendLine($"...and {listed - r.Documents.Count} more.");
        if (r.DryRun && r.Changed > 0) text.Append($"To apply, repeat the call with dry_run false{(filtered ? $" and expected_count {r.Changed}" : "")}.");
        return text.ToString();
    }

    [McpServerTool(Name = "save", Title = "Save to Readwise", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true, OutputSchemaType = typeof(SaveResult))]
    [Description("Save a web page to Readwise Reader by URL, or highlight an exact passage in a document that's already there. For a page, give url. For a highlight, give document_id and passage.")]
    public Task<CallToolResult> Save(
        [Description("The page to save. Readwise fetches it.")] string? url = null,
        [Description("The document to highlight, by ID or Reader link.")] string? document_id = null,
        [Description("The passage to highlight, exactly as it reads in the document. Copy it from get_document.")] string? passage = null,
        [Description("A note on the document or highlight.")] string? note = null,
        [Description("Tags for the document or highlight.")] string[]? tags = null,
        [Description("For a page: new (the Inbox, the default), later, archive or feed.")] string? location = null,
        [Description("For a page: a title to use instead of its own.")] string? title = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var (user, token) = await caller.WithTokenAsync(cancellationToken);
            var highlighting = document_id is not null || passage is not null;
            if (highlighting == url is not null) throw new ToolException("Give url to save a page, or document_id and passage to highlight. Not both.");

            var body = new Dictionary<string, object> { ["saved_using"] = ServerText.Title };
            if (Clean(tags) is { Count: > 0 } wanted) body["tags"] = wanted;
            if (!string.IsNullOrWhiteSpace(note)) body["notes"] = note.Trim();

            if (highlighting)
            {
                if (string.IsNullOrWhiteSpace(document_id) || string.IsNullOrWhiteSpace(passage)) throw new ToolException("A highlight needs both document_id and passage.");
                if (location is not null || title is not null) throw new ToolException("location and title are for saving a page, not for a highlight.");
                var id = DocumentId(document_id);
                var document = library.Document(user.Id, id) ?? throw new ToolException($"No document \"{id}\" in this person's Readwise index. Use the id from search or browse.");
                if (document.Source != "reader") throw new ToolException("That came from outside Reader, and Readwise's API can only highlight Reader documents.");
                body["parent_id"] = id;
                body["content"] = passage.Trim();
            }
            else
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Scheme is not ("http" or "https")) throw new ToolException($"\"{url}\" isn't a full web address. Include https://.");
                body["url"] = url!;
                if (location is not null)
                {
                    var target = Locations.Normalize(location);
                    if (!Locations.Writable.Contains(target)) throw new ToolException($"location is \"{location}\". Use {string.Join(", ", Locations.Writable)}.");
                    body["location"] = target;
                }

                if (!string.IsNullOrWhiteSpace(title)) body["title"] = title.Trim();
            }

            SavedDocument saved;
            bool existed;
            try
            {
                (saved, existed) = await readwise.SaveAsync(token, body, cancellationToken);
            }
            catch (ReadwiseException e) when (highlighting && e.Status == HttpStatusCode.BadRequest)
            {
                throw new ToolException("Readwise couldn't find that passage in the document, so nothing was highlighted. It has to match the text exactly: copy it from get_document, within one paragraph.");
            }

            // Saved either way. If this quick read fails, the next sync picks it up.
            try
            {
                using var brief = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                brief.CancelAfter(TimeSpan.FromSeconds(10));
                await engine.RefreshAsync(user.Id, token, [saved.Id], brief.Token);
            }
            catch (Exception e) when (e is ReadwiseException or HttpRequestException or OperationCanceledException)
            {
                logger.LogInformation("A saved item will be indexed by the next sync");
            }

            worker.Request(user.Id);
            var result = new SaveResult
            {
                Kind = highlighting ? "highlight" : "document",
                Id = saved.Id,
                ReaderUrl = SyncMapper.ReaderUrl(saved.Id),
                AlreadyExisted = existed,
            };
            return Ok(result, existed ? $"Already in Readwise: {result.ReaderUrl} (id {result.Id})"
                : highlighting ? $"Highlighted: {result.ReaderUrl} (id {result.Id})"
                : $"Saved: {result.ReaderUrl} (id {result.Id}). Readwise is fetching the page; its text is searchable a few minutes after that.");
        });

    [McpServerTool(Name = "delete_document", Title = "Delete from Readwise", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(DeleteResult))]
    [Description("Permanently delete one document from Readwise Reader, along with its highlights and notes. This can't be undone; to put something out of sight, archive it with update_documents instead. Without confirm it only reports what would be deleted.")]
    public Task<CallToolResult> DeleteDocument(
        [Description("The document's ID, or its Reader link. One at a time.")] string id,
        [Description("true deletes. Set it only after the person has agreed to delete this document.")] bool confirm = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(logger, users, caller, async () =>
        {
            var (user, token) = await caller.WithTokenAsync(cancellationToken);
            var document = ByIds(user.Id, [id])[0];
            var result = new DeleteResult { Id = document.Id, Title = document.Title, HighlightCount = document.HighlightCount, Deleted = confirm };
            var what = $"\"{document.Title}\"{(document.HighlightCount switch { 0 => "", 1 => " and its 1 highlight", var n => $" and its {n} highlights" })}";
            if (!confirm)
            {
                return Ok(result, $"Not deleted. This would permanently delete {what} from Readwise. Ask the person, then call again with confirm true.");
            }

            // Already gone in Readwise is the outcome asked for.
            await readwise.DeleteAsync(token, document.Id, cancellationToken);
            await library.DeleteDocumentsAsync(user.Id, [document.Id], CancellationToken.None);
            return Ok(result, $"Deleted {what} from Readwise.");
        });
}
