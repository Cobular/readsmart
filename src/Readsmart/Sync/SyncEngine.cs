using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Readsmart.Data;
using Readsmart.Readwise;

namespace Readsmart.Sync;

/// <summary>One person's sync: the backfill, the delta and the nightly deletion sweep.</summary>
public sealed class SyncEngine(
    ReadwiseClient readwise, LibraryStore library, UserStore users, IOptions<ReadsmartOptions> options,
    TimeProvider clock, ILogger<SyncEngine> logger)
{
    private readonly SyncOptions _options = options.Value.Sync;

    /// <summary>
    /// Everything, with full text. The page cursor is saved as it goes, so a restart carries
    /// on instead of starting over.
    /// </summary>
    public async Task BackfillAsync(UserAccount user, string token, CancellationToken ct)
    {
        var startedAt = user.BackfillStartedAt ?? clock.GetUtcNow();
        var state = user.Backfill;
        var page = user.BackfillPage;

        if (state != BackfillState.Highlights)
        {
            do
            {
                ReaderPage result;
                try
                {
                    result = await readwise.ListAsync(token, page, null, withHtml: true, ct);
                }
                catch (ReadwiseException e) when (page is not null && e.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                {
                    logger.LogInformation("The saved backfill page expired; starting the listing again");
                    page = null;
                    result = await readwise.ListAsync(token, null, null, withHtml: true, ct);
                }

                await StoreReaderPageAsync(user.Id, result.Results, ct);
                page = NextPage(result.NextPageCursor, page);
                await users.BackfillProgressAsync(user.Id, BackfillState.Documents, page, result.Count, ct);
            }
            while (page is not null);

            await users.BackfillProgressAsync(user.Id, BackfillState.Highlights, null, null, ct);
        }

        do
        {
            var result = await readwise.ExportAsync(token, page, null, ct);
            await StoreExportPageAsync(user.Id, result.Results, ct);
            page = NextPage(Cursor(result.NextPageCursor), page);
            await users.BackfillProgressAsync(user.Id, BackfillState.Highlights, page, null, ct);
        }
        while (page is not null);

        // A listing this complete is also a sweep. It matters when someone reconnects: rows it
        // didn't touch are gone from Readwise, or belong to a different Readwise account.
        var (documents, annotations) = library.MissingFrom(user.Id, [], startedAt, readerOnly: false);
        await library.DeleteDocumentsAsync(user.Id, documents, ct);
        await library.DeleteAnnotationsAsync(user.Id, annotations, ct);

        // From when the backfill began: anything that changed while it ran comes round again.
        var cursor = startedAt.ToStored();
        await users.BackfillProgressAsync(user.Id, BackfillState.Done, null, null, ct);
        await users.SweptAsync(user.Id, ct);
        await users.SyncedAsync(user.Id, cursor, cursor, ct);
        logger.LogInformation("Backfill finished in {Minutes:0.0} min", (clock.GetUtcNow() - startedAt).TotalMinutes);
    }

    /// <summary>What changed since the last sync. The cursor moves only once every page is stored.</summary>
    public async Task DeltaAsync(UserAccount user, string token, CancellationToken ct)
    {
        var startedAt = clock.GetUtcNow();
        var cursor = user.ReaderCursor ?? startedAt.ToStored();
        var newest = cursor;
        var changed = 0;

        string? page = null;
        do
        {
            var result = await readwise.ListAsync(token, page, Overlapped(cursor), withHtml: true, ct);
            await StoreReaderPageAsync(user.Id, result.Results, ct);
            changed += result.Results.Count;
            foreach (var item in result.Results)
            {
                if (Timestamps.Parse(item.UpdatedAt)?.ToStored() is { } updated && string.CompareOrdinal(updated, newest) > 0) newest = updated;
            }

            page = NextPage(result.NextPageCursor, page);
        }
        while (page is not null);

        do
        {
            var result = await readwise.ExportAsync(token, page, Overlapped(user.ExportCursor ?? cursor), ct);
            await StoreExportPageAsync(user.Id, result.Results, ct);
            page = NextPage(Cursor(result.NextPageCursor), page);
        }
        while (page is not null);

        await users.SyncedAsync(user.Id, newest, startedAt.ToStored(), ct);
        logger.LogDebug("Delta sync read {Count} rows", changed);
    }

    /// <summary>
    /// Finds deletions, which no delta ever mentions, by listing every ID without content.
    /// </summary>
    public async Task SweepAsync(UserAccount user, string token, CancellationToken ct)
    {
        var startedAt = clock.GetUtcNow();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            var result = await readwise.ListAsync(token, page, null, withHtml: false, ct);
            listed.UnionWith(result.Results.Select(r => r.Id));
            page = NextPage(result.NextPageCursor, page);
        }
        while (page is not null);

        var (documents, annotations) = library.MissingFrom(user.Id, listed, startedAt, readerOnly: true);

        // Ask for a few by ID before deleting: a listing that came back short would otherwise
        // empty the index without a sound.
        foreach (var id in documents.Take(5).Concat(annotations.Take(3)))
        {
            if (await readwise.GetAsync(token, id, withHtml: false, ct) is not null)
            {
                throw new ReadwiseException("The nightly sweep's listing was incomplete, so nothing was deleted.");
            }
        }

        await library.DeleteDocumentsAsync(user.Id, documents, ct);
        await library.DeleteAnnotationsAsync(user.Id, annotations, ct);
        await users.SweptAsync(user.Id, ct);
        logger.LogInformation("Sweep listed {Listed} rows and removed {Documents} documents and {Annotations} highlights or notes",
            listed.Count, documents.Count, annotations.Count);
    }

    /// <summary>
    /// Reads recent changes now, ahead of a write that depends on them. The cursor stays
    /// where it is: the next delta reads the same rows again, harmlessly.
    /// </summary>
    public async Task CatchUpAsync(UserAccount user, string token, CancellationToken ct)
    {
        string? page = null;
        do
        {
            var result = await readwise.ListAsync(token, page, Overlapped(user.ReaderCursor ?? clock.GetUtcNow().ToStored()), withHtml: true, ct);
            await StoreReaderPageAsync(user.Id, result.Results, ct);
            page = NextPage(result.NextPageCursor, page);
        }
        while (page is not null);
    }

    /// <summary>Brings one document up to date now, after a save or a new highlight.</summary>
    public async Task RefreshAsync(string userId, string token, IEnumerable<string> ids, CancellationToken ct)
    {
        var items = new List<ReaderItem>();
        foreach (var id in ids)
        {
            if (await readwise.GetAsync(token, id, withHtml: true, ct) is { } item) items.Add(item);
        }

        await StoreReaderPageAsync(userId, items, ct);
    }

    private async Task StoreReaderPageAsync(string userId, List<ReaderItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return;

        var documents = items.Where(i => !i.IsAnnotation).ToList();
        var known = library.ContentHashes(userId, documents.Select(d => d.Id).ToList());

        // Parsing happens here, outside the write lock.
        var writes = documents.Select(item =>
        {
            var html = item.HtmlContent ?? item.Content ?? "";
            var hash = LibraryStore.Hash(html);
            var write = SyncMapper.Document(item);
            return known.GetValueOrDefault(item.Id) == hash
                ? write
                : write with { ContentHash = hash, Chunks = Chunker.Split(HtmlText.Extract(html)) };
        }).ToList();

        var annotations = items.Where(i => i.IsAnnotation).Select(SyncMapper.Annotation).OfType<AnnotationWrite>().ToList();
        await library.StoreAsync(userId, writes, annotations, ct);
    }

    private async Task StoreExportPageAsync(string userId, List<ExportBook> books, CancellationToken ct)
    {
        // Reader's own highlights already came through the Reader API.
        var others = books.Where(b => !string.Equals(b.Source, "reader", StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count == 0) return;

        var live = others.Where(b => !b.IsDeleted).ToList();
        await library.StoreAsync(userId,
            live.Select(SyncMapper.Book).ToList(),
            live.SelectMany(b => b.Highlights.Where(h => !h.IsDeleted && !h.IsDiscard).Select(h => SyncMapper.Highlight(b, h))).ToList(), ct);

        await library.DeleteDocumentsAsync(userId, others.Where(b => b.IsDeleted).Select(b => SyncMapper.BookId(b.UserBookId)).ToList(), ct);
        await library.DeleteAnnotationsAsync(userId,
            live.SelectMany(b => b.Highlights).Where(h => h.IsDeleted || h.IsDiscard).Select(h => SyncMapper.HighlightId(h.Id)).ToList(), ct);
    }

    private string Overlapped(string cursor) =>
        ((Timestamps.Parse(cursor) ?? clock.GetUtcNow()) - _options.Overlap).ToStored();

    /// <summary>Readwise ending a listing by repeating its cursor would otherwise loop forever.</summary>
    private static string? NextPage(string? next, string? current) =>
        string.IsNullOrEmpty(next) || next == current ? null : next;

    private static string? Cursor(JsonElement cursor) => cursor.ValueKind switch
    {
        JsonValueKind.String => cursor.GetString(),
        JsonValueKind.Number => cursor.GetRawText(),
        _ => null,
    };
}
