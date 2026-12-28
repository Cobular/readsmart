using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Readsmart.Fakes;

/// <summary>One item in a fake library: a document, or a highlight or note when it has a parent.</summary>
public sealed class FakeItem
{
    public required string Id { get; init; }
    public string? Url { get; set; }
    public string? SourceUrl { get; set; }
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Site { get; set; } = "";
    public string Category { get; set; } = "article";
    public string? Location { get; set; } = "new";
    public List<string> Tags { get; set; } = [];
    public string Html { get; set; } = "";
    public string? Content { get; set; }
    public string Notes { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? ImageUrl { get; set; }
    public string? ParentId { get; init; }
    public double Progress { get; set; }
    public DateTimeOffset? Published { get; set; }
    public DateTimeOffset? Opened { get; set; }
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class FakeLibrary
{
    public ConcurrentDictionary<string, FakeItem> Items { get; } = new();
    public List<JsonObject> Books { get; } = [];

    public FakeItem Add(FakeItem item) => Items[item.Id] = item;
}

/// <summary>
/// Readwise's API as its documentation describes it, over made-up libraries, with the quirks
/// that matter: deletions are never announced, and an update replaces every tag.
/// </summary>
public sealed class FakeReadwise
{
    public ConcurrentDictionary<string, FakeLibrary> Libraries { get; } = new();
    public ConcurrentQueue<string> Calls { get; } = new();
    public int PageSize { get; set; } = 10;

    /// <summary>Answers the next calls to a path that contains the key.</summary>
    public ConcurrentQueue<(string Path, HttpStatusCode Status, int RetryAfter)> Failures { get; } = new();

    /// <summary>IDs that a full listing leaves out, as a listing cut short would.</summary>
    public HashSet<string> MissingFromListing { get; } = [];
    private int _saved;

    public void Map(IEndpointRouteBuilder routes)
    {
        var app = routes.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var path = $"{http.Request.Method} {http.Request.Path}{http.Request.QueryString}";
            Calls.Enqueue(path);
            if (Failures.TryPeek(out var failure) && path.Contains(failure.Path) && Failures.TryDequeue(out _))
            {
                if (failure.RetryAfter > 0) http.Response.Headers.RetryAfter = failure.RetryAfter.ToString(CultureInfo.InvariantCulture);
                return Results.StatusCode((int)failure.Status);
            }

            return Library(http) is null ? Results.StatusCode(401) : await next(context);
        });

        app.MapGet("/v2/auth/", () => Results.NoContent());

        app.MapGet("/v3/list/", (HttpContext http, string? id, string? pageCursor, string? updatedAfter, bool? withHtmlContent) =>
        {
            var items = Library(http)!.Items.Values.OrderByDescending(i => i.UpdatedAt).ThenBy(i => i.Id, StringComparer.Ordinal).AsEnumerable();
            if (id is not null) items = items.Where(i => i.Id == id);
            else items = items.Where(i => !MissingFromListing.Contains(i.Id));
            if (updatedAfter is not null) items = items.Where(i => i.UpdatedAt > DateTimeOffset.Parse(updatedAfter, CultureInfo.InvariantCulture));
            var all = items.ToList();
            var skip = pageCursor is null ? 0 : int.Parse(pageCursor, CultureInfo.InvariantCulture);
            var next = skip + PageSize;
            return Results.Json(new
            {
                count = all.Count,
                nextPageCursor = next < all.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
                results = all.Skip(skip).Take(PageSize).Select(i => Row(i, withHtmlContent == true)),
            });
        });

        app.MapGet("/v2/export/", (HttpContext http, string? updatedAfter) =>
        {
            var books = Library(http)!.Books.Where(b => updatedAfter is null
                || DateTimeOffset.Parse(b["_updated"]!.GetValue<string>(), CultureInfo.InvariantCulture) > DateTimeOffset.Parse(updatedAfter, CultureInfo.InvariantCulture)).ToList();
            return Results.Json(new { count = books.Count, nextPageCursor = (string?)null, results = books });
        });

        app.MapPatch("/v3/update/{id}/", (HttpContext http, string id, JsonObject patch) =>
            Update(Library(http)!, id, patch) is { } error ? Results.Json(new { detail = error }, statusCode: error == "Not found" ? 404 : 400) : Results.Json(new { id }));

        app.MapPatch("/v3/bulk_update/", (HttpContext http, JsonObject body) =>
        {
            var updates = body["updates"]!.AsArray();
            if (updates.Count > 50) return Results.StatusCode(400);
            var results = updates.Select(u =>
            {
                var id = u!["id"]!.GetValue<string>();
                var error = Update(Library(http)!, id, u.AsObject());
                return new { id, success = error is null, error };
            }).ToList();
            return Results.Json(new { results }, statusCode: results.All(r => r.success) ? 200 : 207);
        });

        app.MapPost("/v3/save/", (HttpContext http, JsonObject body) =>
        {
            var library = Library(http)!;
            var tags = body["tags"]?.AsArray().Select(t => t!.GetValue<string>()).ToList() ?? [];
            var id = $"01new{Interlocked.Increment(ref _saved):D21}";
            if (body["parent_id"]?.GetValue<string>() is { } parent)
            {
                var text = body["content"]!.GetValue<string>();
                if (!library.Items.TryGetValue(parent, out var document) || !Plain(document.Html).Contains(text)) return Results.StatusCode(400);
                library.Add(new FakeItem { Id = id, ParentId = parent, Category = "highlight", Location = null, Content = text, Notes = body["notes"]?.GetValue<string>() ?? "", Tags = tags });
                return Results.Json(new { id, url = $"https://read.readwise.io/read/{id}" }, statusCode: 201);
            }

            var url = body["url"]!.GetValue<string>();
            if (library.Items.Values.FirstOrDefault(i => i.SourceUrl == url) is { } existing) return Results.Json(new { id = existing.Id, url = existing.Url });
            library.Add(new FakeItem
            {
                Id = id,
                SourceUrl = url,
                Title = body["title"]?.GetValue<string>() ?? url,
                Location = body["location"]?.GetValue<string>() ?? "new",
                Html = "<p>A page saved through the API.</p>",
                Tags = tags,
                Notes = body["notes"]?.GetValue<string>() ?? "",
            });
            return Results.Json(new { id, url = $"https://read.readwise.io/new/read/{id}" }, statusCode: 201);
        });

        app.MapDelete("/v3/delete/{id}/", (HttpContext http, string id) =>
        {
            var items = Library(http)!.Items;
            foreach (var child in items.Values.Where(i => i.ParentId == id)) items.TryRemove(child.Id, out _);
            return items.TryRemove(id, out _) ? Results.NoContent() : Results.NotFound();
        });
    }

    private FakeLibrary? Library(HttpContext http) =>
        Libraries.GetValueOrDefault(http.Request.Headers.Authorization.ToString().Replace("Token ", ""));

    private static string Plain(string html) => WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));

    private static string? Update(FakeLibrary library, string id, JsonObject patch)
    {
        if (!library.Items.TryGetValue(id, out var item)) return "Not found";
        if (patch["location"]?.GetValue<string>() is { } location)
        {
            if (location is not ("new" or "later" or "archive" or "feed")) return "Invalid location";
            item.Location = location;
        }

        if (patch["tags"] is JsonArray tags) item.Tags = [.. tags.Select(t => t!.GetValue<string>())];
        if (patch["notes"]?.GetValue<string>() is { } notes) item.Notes = notes;
        if (patch["reading_progress"]?.GetValue<double>() is { } progress) item.Progress = progress;
        if (patch["seen"]?.GetValue<bool>() is { } seen) item.Opened = seen ? DateTimeOffset.UtcNow : null;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        return null;
    }

    private static Dictionary<string, object?> Row(FakeItem i, bool html)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = i.Id,
            ["url"] = i.Url ?? $"https://read.readwise.io/read/{i.Id}",
            ["source_url"] = i.SourceUrl,
            ["title"] = i.Title,
            ["author"] = i.Author,
            ["source"] = "Reader",
            ["category"] = i.Category,
            ["location"] = i.Location,
            ["tags"] = i.Tags.ToDictionary(t => t.ToLowerInvariant(), t => new { name = t, type = "manual", created = 1700000000000 }),
            ["site_name"] = i.Site,
            ["word_count"] = Plain(i.Html).Split(' ').Length,
            ["reading_time"] = $"{Math.Max(1, Plain(i.Html).Split(' ').Length / 220)} mins",
            ["created_at"] = i.SavedAt,
            ["updated_at"] = i.UpdatedAt,
            ["notes"] = i.Notes,
            ["published_date"] = i.Published is { } p ? p.ToUnixTimeMilliseconds() : null,
            ["summary"] = i.Summary,
            ["image_url"] = i.ImageUrl,
            ["parent_id"] = i.ParentId,
            ["reading_progress"] = i.Progress,
            ["first_opened_at"] = i.Opened,
            ["last_opened_at"] = i.Opened,
            ["saved_at"] = i.SavedAt,
            ["last_moved_at"] = i.SavedAt,
            ["content"] = i.Content,
        };
        if (html) row["html_content"] = i.Html;
        return row;
    }
}
