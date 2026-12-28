using System.Text.Json;
using System.Text.Json.Serialization;

namespace Readsmart.Readwise;

public sealed record ReaderPage(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("nextPageCursor")] string? NextPageCursor,
    [property: JsonPropertyName("results")] List<ReaderItem> Results);

/// <summary>One row of <c>/api/v3/list/</c>: a document, a highlight or a note.</summary>
public sealed record ReaderItem
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("source_url")] public string? SourceUrl { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("location")] public string? Location { get; init; }
    [JsonPropertyName("tags")] public JsonElement Tags { get; init; }
    [JsonPropertyName("site_name")] public string? SiteName { get; init; }
    [JsonPropertyName("word_count")] public int? WordCount { get; init; }
    [JsonPropertyName("reading_time")] public string? ReadingTime { get; init; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; init; }
    [JsonPropertyName("notes")] public string? Notes { get; init; }

    /// <summary>An ISO date or a Unix time in milliseconds; Reader has returned both.</summary>
    [JsonPropertyName("published_date")] public JsonElement PublishedDate { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; init; }
    [JsonPropertyName("content")] public string? Content { get; init; }
    [JsonPropertyName("html_content")] public string? HtmlContent { get; init; }
    [JsonPropertyName("parent_id")] public string? ParentId { get; init; }
    [JsonPropertyName("highlight_offset")] public int? HighlightOffset { get; init; }
    [JsonPropertyName("reading_progress")] public double? ReadingProgress { get; init; }
    [JsonPropertyName("first_opened_at")] public string? FirstOpenedAt { get; init; }
    [JsonPropertyName("last_opened_at")] public string? LastOpenedAt { get; init; }
    [JsonPropertyName("saved_at")] public string? SavedAt { get; init; }

    [JsonIgnore] public bool IsAnnotation => ParentId is not null || Category is "highlight" or "note";
}

public sealed record ExportPage(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("nextPageCursor")] JsonElement NextPageCursor,
    [property: JsonPropertyName("results")] List<ExportBook> Results);

public sealed record ExportBook
{
    [JsonPropertyName("user_book_id")] public long UserBookId { get; init; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("readable_title")] public string? ReadableTitle { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("cover_image_url")] public string? CoverImageUrl { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("document_note")] public string? DocumentNote { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
    [JsonPropertyName("readwise_url")] public string? ReadwiseUrl { get; init; }
    [JsonPropertyName("source_url")] public string? SourceUrl { get; init; }
    [JsonPropertyName("book_tags")] public JsonElement BookTags { get; init; }
    [JsonPropertyName("highlights")] public List<ExportHighlight> Highlights { get; init; } = [];
}

public sealed record ExportHighlight
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; init; }
    [JsonPropertyName("is_discard")] public bool IsDiscard { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("note")] public string? Note { get; init; }
    [JsonPropertyName("location")] public int? Location { get; init; }
    [JsonPropertyName("tags")] public JsonElement Tags { get; init; }
    [JsonPropertyName("highlighted_at")] public string? HighlightedAt { get; init; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; init; }
    [JsonPropertyName("readwise_url")] public string? ReadwiseUrl { get; init; }
}

/// <summary>Fields left null are left alone in Readwise.</summary>
public sealed record DocumentPatch
{
    [JsonPropertyName("location"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Location { get; init; }
    [JsonPropertyName("tags"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Tags { get; init; }
    [JsonPropertyName("notes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Notes { get; init; }
    [JsonPropertyName("seen"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Seen { get; init; }
    [JsonPropertyName("reading_progress"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? ReadingProgress { get; init; }

    [JsonIgnore] public bool IsEmpty => Location is null && Tags is null && Notes is null && Seen is null && ReadingProgress is null;
}

public sealed record BulkResult(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("error")] string? Error);

public sealed record SavedDocument(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("url")] string? Url);
