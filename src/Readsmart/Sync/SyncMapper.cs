using System.Text.Json;
using Readsmart.Data;
using Readsmart.Readwise;
using Readsmart.Search;

namespace Readsmart.Sync;

/// <summary>Readwise's shapes to ours.</summary>
public static class SyncMapper
{
    public static string ReaderUrl(string id) => $"https://read.readwise.io/read/{id}";

    public static DocumentWrite Document(ReaderItem item) => new()
    {
        Id = item.Id,
        Source = "reader",
        Url = ReaderUrl(item.Id),
        SourceUrl = WebUrl(item.SourceUrl),
        Title = Clean(item.Title),
        Author = Clean(item.Author),
        Site = Clean(item.SiteName),
        Summary = Clean(item.Summary),
        Notes = item.Notes?.Trim() ?? "",
        Tags = Tags(item.Tags),
        Category = item.Category ?? "",
        Location = item.Location ?? "",
        ImageUrl = WebUrl(item.ImageUrl),
        WordCount = item.WordCount,
        ReadingTime = item.ReadingTime,
        ReadingProgress = Math.Clamp(item.ReadingProgress ?? 0, 0, 1),
        PublishedAt = Date(item.PublishedDate),
        SavedAt = Date(item.SavedAt ?? item.CreatedAt),
        UpdatedAt = Date(item.UpdatedAt),
        FirstOpenedAt = Date(item.FirstOpenedAt),
        LastOpenedAt = Date(item.LastOpenedAt),
    };

    /// <summary>Null for a highlight or note with no parent, which nothing could open.</summary>
    public static AnnotationWrite? Annotation(ReaderItem item) => item.ParentId is null ? null : new AnnotationWrite
    {
        Id = item.Id,
        Source = "reader",
        Kind = item.Category == "note" ? "note" : "highlight",
        ParentId = item.ParentId,
        Text = item.Content?.Trim() ?? "",
        Note = item.Category == "note" ? "" : item.Notes?.Trim() ?? "",
        Tags = Tags(item.Tags),
        Url = ReaderUrl(item.Id),
        Position = item.HighlightOffset,
        CreatedAt = Date(item.CreatedAt),
    };

    public static string BookId(long id) => $"book:{id}";
    public static string HighlightId(long id) => $"highlight:{id}";

    public static DocumentWrite Book(ExportBook book) => new()
    {
        Id = BookId(book.UserBookId),
        Source = "readwise",
        Url = WebUrl(book.ReadwiseUrl) ?? $"https://readwise.io/bookreview/{book.UserBookId}",
        SourceUrl = WebUrl(book.SourceUrl),
        Title = Clean(string.IsNullOrWhiteSpace(book.ReadableTitle) ? book.Title : book.ReadableTitle),
        Author = Clean(book.Author),
        Site = Clean(book.Source),
        Summary = Clean(book.Summary),
        Notes = book.DocumentNote?.Trim() ?? "",
        Tags = Tags(book.BookTags),
        Category = book.Category ?? "",
        Location = Locations.Readwise,
        ImageUrl = WebUrl(book.CoverImageUrl),
        SavedAt = book.Highlights.Select(h => Date(h.HighlightedAt ?? h.CreatedAt)).Max(),
        UpdatedAt = book.Highlights.Select(h => Date(h.UpdatedAt)).Max(),
    };

    public static AnnotationWrite Highlight(ExportBook book, ExportHighlight highlight) => new()
    {
        Id = HighlightId(highlight.Id),
        Source = "readwise",
        Kind = "highlight",
        ParentId = BookId(book.UserBookId),
        Text = highlight.Text?.Trim() ?? "",
        Note = highlight.Note?.Trim() ?? "",
        Tags = Tags(highlight.Tags),
        Url = WebUrl(highlight.ReadwiseUrl) ?? $"https://readwise.io/open/{highlight.Id}",
        Position = highlight.Location,
        CreatedAt = Date(highlight.HighlightedAt ?? highlight.CreatedAt),
    };

    private static string Clean(string? value) =>
        value is null ? "" : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Only http and https. These end up in <c>href</c> and <c>src</c>, and emails arrive with
    /// a <c>mailto:</c> address no browser can usefully open.
    /// </summary>
    private static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? value : null;

    private static string? Date(string? value) => Timestamps.Parse(value)?.ToStored();

    private static string? Date(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Date(value.GetString()),
        JsonValueKind.Number when value.TryGetInt64(out var ms) && Math.Abs(ms) < 253_402_300_800_000 =>
            DateTimeOffset.FromUnixTimeMilliseconds(ms).ToStored(),
        _ => null,
    };

    /// <summary>Tags come as an object keyed by tag, as a list of objects, or as a list of names.</summary>
    private static List<string> Tags(JsonElement tags)
    {
        IEnumerable<string?> names = tags.ValueKind switch
        {
            JsonValueKind.Object => tags.EnumerateObject().Select(p => Name(p.Value) ?? p.Name),
            JsonValueKind.Array => tags.EnumerateArray().Select(Name),
            _ => [],
        };
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

        static string? Name(JsonElement tag) => tag.ValueKind switch
        {
            JsonValueKind.String => tag.GetString(),
            JsonValueKind.Object when tag.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String => name.GetString(),
            _ => null,
        };
    }
}
