using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Readsmart.Mcp;

/// <summary>Shared by every tool, so parameters, results and schemas agree on snake_case.</summary>
public static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        // Titles and snippets are for reading: "é", not "\u00e9".
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

[Description("What was searched, and how current it is.")]
public sealed record Searched
{
    [Description("The scope in words, such as \"Library + Feed\".")] public required string Scope { get; init; }
    [Description("How many documents the filters left to search.")] public required int Documents { get; init; }
    public required string Freshness { get; init; }
    public string? LastSyncedAt { get; init; }
    public IReadOnlyList<string>? Filters { get; init; }
    [Description("Present when results may be incomplete or stale. Tell the person.")] public string? Warning { get; init; }
}

public sealed record SnippetResult
{
    [Description("passage, highlight, note or summary.")] public required string Kind { get; init; }
    [Description("Matches are marked **like this**.")] public required string Text { get; init; }
    [Description("Pass to get_document as from_passage to read around it.")] public int? Passage { get; init; }
}

public record DocumentResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Author { get; init; }
    public string? Site { get; init; }
    [Description("new (Inbox), later, shortlist, archive, feed, or readwise for highlights from outside Reader.")] public required string Location { get; init; }
    public string? Category { get; init; }
    public string? SavedAt { get; init; }
    public string? LastOpenedAt { get; init; }
    [Description("0 to 1.")] public required double ReadingProgress { get; init; }
    public required int HighlightCount { get; init; }
    public required string ReaderUrl { get; init; }

    // With detail: "full", and in get_document.
    public string? SourceUrl { get; init; }
    public string? PublishedAt { get; init; }
    public string? FirstOpenedAt { get; init; }
    public string? Summary { get; init; }
    public string? DocumentNote { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public int? WordCount { get; init; }
    public string? ReadingTime { get; init; }
}

public sealed record SearchHitResult : DocumentResult
{
    // Internal, so the serializer never mistakes it for a way to build one from JSON.
    [SetsRequiredMembers]
    internal SearchHitResult(DocumentResult document, string match, IReadOnlyList<SnippetResult> snippets) : base(document) =>
        (Match, Snippets) = (match, snippets);

    [Description("keyword, semantic or both.")] public required string Match { get; init; }
    public required IReadOnlyList<SnippetResult> Snippets { get; init; }
}

public sealed record NearMatches
{
    public required string Location { get; init; }
    public required int Documents { get; init; }
}

public sealed record SearchResult
{
    public required Searched Searched { get; init; }
    [Description("Documents that matched, at most 200.")] public required int Total { get; init; }
    public required IReadOnlyList<SearchHitResult> Results { get; init; }
    [Description("Pass as cursor for the next page.")] public string? NextCursor { get; init; }
    [Description("When nothing matched under the filters: where the same words do match.")] public IReadOnlyList<NearMatches>? NearMatches { get; init; }
}

public sealed record BrowseResult
{
    public required Searched Searched { get; init; }
    public required int Total { get; init; }
    public required IReadOnlyList<DocumentResult> Results { get; init; }
    public string? NextCursor { get; init; }
}

public sealed record SimilarResult
{
    public required Searched Searched { get; init; }
    public required DocumentResult Document { get; init; }
    public required IReadOnlyList<SimilarDocument> Results { get; init; }
}

public sealed record SimilarDocument : DocumentResult
{
    [SetsRequiredMembers]
    internal SimilarDocument(DocumentResult document, double similarity) : base(document) => Similarity = similarity;

    [Description("Cosine similarity. Above about 0.95 is probably a duplicate.")] public required double Similarity { get; init; }
}

public sealed record HighlightResult
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public string? Note { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string? HighlightedAt { get; init; }
}

public sealed record OutlineEntry
{
    public required int Passage { get; init; }
    public required int Level { get; init; }
    public required string Heading { get; init; }
}

public sealed record DocumentDetail
{
    public required DocumentResult Document { get; init; }
    [Description("How many passages the full text has.")] public required int PassageCount { get; init; }
    public int? FromPassage { get; init; }
    public int? ToPassage { get; init; }
    public string? Text { get; init; }
    [Description("Pass as from_passage to keep reading. Absent at the end.")] public int? Next { get; init; }
    public IReadOnlyList<OutlineEntry>? Outline { get; init; }
    public IReadOnlyList<HighlightResult>? Highlights { get; init; }
    [Description("Highlights left out to stay inside the budget.")] public int? HighlightsOmitted { get; init; }
    public required string Freshness { get; init; }
    public string? Warning { get; init; }
}

public sealed record EmbeddingStatus
{
    [Description("False when this server has no embedding model, so search is keyword-only.")] public required bool Enabled { get; init; }
    public required int PassagesDone { get; init; }
    public required int PassagesTotal { get; init; }
    public required int Percent { get; init; }
    public string? Eta { get; init; }
}

public sealed record StatusResult
{
    [Description("connected, or rejected when Readwise no longer accepts the token.")] public required string ReadwiseToken { get; init; }
    public required int Documents { get; init; }
    public required IReadOnlyDictionary<string, int> DocumentsByLocation { get; init; }
    public required int Highlights { get; init; }
    public required string Freshness { get; init; }
    public string? LastSyncedAt { get; init; }
    public string? LastDeletionSweepAt { get; init; }
    public required bool Syncing { get; init; }
    [Description("Present while the first import runs.")] public string? Import { get; init; }
    public required EmbeddingStatus Embeddings { get; init; }
    public string? LastError { get; init; }
    public string? LastErrorAt { get; init; }
    public string? Warning { get; init; }
    public required string SettingsUrl { get; init; }
}

public sealed record UpdateItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    [Description("What changes, such as \"location: later -> archive\". Empty when it already matches.")] public required IReadOnlyList<string> Changes { get; init; }
    [Description("Why Readwise refused this one.")] public string? Error { get; init; }
}

public sealed record UpdateResult
{
    [Description("True means nothing was changed.")] public required bool DryRun { get; init; }
    [Description("Documents the IDs or filter selected.")] public required int Matched { get; init; }
    [Description("Documents changed, or that would change.")] public required int Changed { get; init; }
    public required int Failed { get; init; }
    [Description("The documents affected, at most 50 of them. Failures come first.")] public required IReadOnlyList<UpdateItem> Documents { get; init; }
    public string? Freshness { get; init; }
}

public sealed record SaveResult
{
    [Description("document or highlight.")] public required string Kind { get; init; }
    public required string Id { get; init; }
    public required string ReaderUrl { get; init; }
    [Description("It was already in Readwise.")] public required bool AlreadyExisted { get; init; }
}

public sealed record DeleteResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required int HighlightCount { get; init; }
    [Description("False means this was a preview, and nothing was deleted.")] public required bool Deleted { get; init; }
}
