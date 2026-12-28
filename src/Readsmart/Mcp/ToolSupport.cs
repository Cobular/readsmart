using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using Readsmart.Auth;
using Readsmart.Data;
using Readsmart.Readwise;
using Readsmart.Search;

namespace Readsmart.Mcp;

/// <summary>A mistake the caller can fix. The message says how.</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>
/// Whose call this is, and that their Readwise is connected. The ID comes from the verified
/// token and nowhere else.
/// </summary>
public sealed class Caller(IHttpContextAccessor http, UserStore users, ReadsmartOptions options)
{
    public string UserId => AuthSetup.UserId(http.HttpContext!.User)
        ?? throw new InvalidOperationException("A tool ran without an authenticated user.");

    /// <summary>For reading. A rejected token still leaves a searchable, if stale, index.</summary>
    public async Task<UserAccount> ConnectedAsync(CancellationToken ct)
    {
        var user = users.Find(UserId);
        if (user is null)
        {
            await users.SeenAsync(UserId, null, ct);
            user = users.Find(UserId)!;
        }

        return user.TokenState != TokenState.None ? user : throw new ToolException(
            $"Readwise isn't connected yet. Ask the person to open {options.SettingsUrl}, sign in, and save their Readwise access token. Their library starts importing right away.");
    }

    /// <summary>For writing, which needs a token Readwise still accepts.</summary>
    public async Task<(UserAccount User, string Token)> WithTokenAsync(CancellationToken ct)
    {
        var user = await ConnectedAsync(ct);
        return user.TokenState == TokenState.Ok && users.ReadwiseToken(user.Id) is { } token
            ? (user, token)
            : throw new ToolException($"Readwise no longer accepts the saved token. Ask the person to save a new one at {options.SettingsUrl}.");
    }
}

public static partial class ToolSupport
{
    /// <summary>Turns failures into tool errors an agent can act on, and logs only the unexpected ones.</summary>
    public static async Task<CallToolResult> RunAsync(ILogger logger, UserStore users, Caller caller, Func<Task<CallToolResult>> work)
    {
        try
        {
            return await work();
        }
        catch (ToolException e)
        {
            return Error(e.Message);
        }
        catch (ReadwiseTokenRejectedException)
        {
            await users.TokenRejectedAsync(caller.UserId);
            return Error("Readwise no longer accepts the saved token, so nothing was changed. Ask the person to save a new one on the settings page; index_status has the link.");
        }
        catch (ReadwiseException e)
        {
            return Error(e.Message);
        }
        catch (HttpRequestException)
        {
            return Error("Readwise couldn't be reached. Try again in a minute.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "A tool failed");
            return Error("Something went wrong on this server. Trying again may work; if not, index_status shows whether the index is healthy.");
        }
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    public static CallToolResult Ok<T>(T result, string text, IEnumerable<DocumentResult>? links = null) => new()
    {
        StructuredContent = JsonSerializer.SerializeToElement(result, ToolJson.Options),
        Content =
        [
            new TextContentBlock { Text = text },
            .. (links ?? []).Select(d => new ResourceLinkBlock { Uri = d.ReaderUrl, Name = d.Title.Length > 0 ? d.Title : d.Id, MimeType = "text/html" }),
        ],
    };

    // Arguments

    [GeneratedRegex(@"^(\d{1,4})([dwmy])$", RegexOptions.IgnoreCase)]
    private static partial Regex Relative();

    /// <summary>An ISO date, an ISO date and time, or an age such as "7d".</summary>
    public static DateTimeOffset? Date(string? value, string name, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (Relative().Match(value) is { Success: true } age)
        {
            var count = int.Parse(age.Groups[1].Value, CultureInfo.InvariantCulture);
            return age.Groups[2].Value.ToLowerInvariant() switch
            {
                "d" => now.AddDays(-count),
                "w" => now.AddDays(-7 * count),
                "m" => now.AddMonths(-count),
                _ => now.AddYears(-count),
            };
        }

        return Timestamps.Parse(value) ?? throw new ToolException(
            $"{name} is \"{value}\", which isn't a date. Use a date like 2026-07-01, or an age like 7d, 2w, 3m or 1y.");
    }

    public static List<string> LocationList(string[]? values)
    {
        var locations = (values ?? []).Select(Locations.Normalize).Distinct().ToList();
        // "all" is the default, spelt out.
        if (locations.Contains("all")) return [];
        if (locations.Remove("library")) locations = [.. locations.Union(Locations.Reader.Where(l => l != "feed"))];
        if (locations.FirstOrDefault(l => !Locations.All.Contains(l)) is { } unknown)
        {
            throw new ToolException($"\"{unknown}\" isn't a location. Use any of: {string.Join(", ", Locations.All)}, or library for everything outside the Feed.");
        }

        return locations;
    }

    public static readonly string[] Categories = ["article", "email", "rss", "pdf", "epub", "tweet", "video", "books", "articles", "tweets", "podcasts", "supplementals"];

    public static List<string> CategoryList(string[]? values)
    {
        var categories = (values ?? []).Select(v => v.Trim().ToLowerInvariant()).Distinct().ToList();
        if (categories.FirstOrDefault(c => !Categories.Contains(c)) is { } unknown)
        {
            throw new ToolException($"\"{unknown}\" isn't a category. Reader uses {string.Join(", ", Categories.Take(7))}; highlights from elsewhere use {string.Join(", ", Categories.Skip(7))}.");
        }

        return categories;
    }

    [GeneratedRegex(@"^https?://(?:read\.)?readwise\.io/(?:[a-z]+/)*read/([A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ReaderLink();

    /// <summary>People paste links; agents pass IDs.</summary>
    public static string DocumentId(string value)
    {
        value = value.Trim();
        return ReaderLink().Match(value) is { Success: true } link ? link.Groups[1].Value : value;
    }

    // Cursors

    /// <summary>An offset tied to the query it belongs to, so it can't page through a different one.</summary>
    public static string Cursor(int offset, string fingerprint) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{offset}:{Fingerprint(fingerprint)}"));

    public static int Offset(string? cursor, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return 0;
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':');
            if (parts.Length == 2 && parts[1] == Fingerprint(fingerprint)
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) return offset;
        }
        catch (FormatException)
        {
        }

        throw new ToolException("That cursor belongs to a different query. Repeat the call with the same arguments it came from, or leave cursor out to start again.");
    }

    private static string Fingerprint(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];

    // Results

    public static DocumentResult Describe(DocumentRow d, bool full) => new()
    {
        Id = d.Id,
        Title = d.Title,
        Author = Some(d.Author),
        Site = Some(d.Site),
        Location = d.Location,
        Category = Some(d.Category),
        SavedAt = Day(d.SavedAt),
        LastOpenedAt = Day(d.LastOpenedAt),
        ReadingProgress = Math.Round(d.ReadingProgress, 2),
        HighlightCount = d.HighlightCount,
        ReaderUrl = d.Url,
        SourceUrl = full ? d.SourceUrl : null,
        PublishedAt = full ? Day(d.PublishedAt) : null,
        FirstOpenedAt = full ? Day(d.FirstOpenedAt) : null,
        Summary = full ? Some(d.Summary) : null,
        DocumentNote = full ? Some(d.Notes) : null,
        Tags = full && d.Tags.Count > 0 ? d.Tags : null,
        WordCount = full ? d.WordCount : null,
        ReadingTime = full ? Some(d.ReadingTime) : null,
    };

    public static string? Some(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public static string? Day(string? stored) => stored?[..10];

    public static Searched Scope(IndexState state, SearchFilter filter, int documents, bool semanticMissing = false)
    {
        var warnings = new List<string>();
        if (state.Warning is { } warning) warnings.Add(warning);
        if (semanticMissing) warnings.Add("Semantic search isn't available on this server, so only keywords were matched.");
        else if (state.Embedding is { Enabled: true, Complete: false } e)
        {
            warnings.Add($"Semantic matches may be missing: embedding is {e.Percent}% done" + (e.Remaining is { } left ? $", {IndexState.Duration(left)} left." : "."));
        }

        return new Searched
        {
            Scope = Locations.Describe(filter.Locations),
            Documents = documents,
            Freshness = state.Freshness,
            LastSyncedAt = state.User.LastSyncAt?.ToString("u", CultureInfo.InvariantCulture),
            Filters = filter.IsEmpty ? null : filter.Describe(),
            Warning = warnings.Count == 0 ? null : string.Join(" ", warnings),
        };
    }

    /// <summary>"Library + Feed, 9,412 docs, synced 3 min ago", and the filters and warnings under it.</summary>
    public static string Header(Searched s)
    {
        var text = $"Searched {s.Scope}: {s.Documents.ToString("N0", CultureInfo.InvariantCulture)} docs, {s.Freshness}.";
        var filters = s.Filters?.Where(f => !f.StartsWith("locations:", StringComparison.Ordinal)).ToList();
        if (filters is { Count: > 0 }) text += $" Filters: {string.Join("; ", filters)}.";
        if (s.Warning is { } warning) text += $"\nNote: {warning}";
        return text;
    }

    public static string Line(DocumentResult d)
    {
        var parts = new List<string>();
        if (d.Author is not null) parts.Add(d.Author);
        if (d.Site is not null && d.Site != d.Author) parts.Add(d.Site);
        parts.Add(Locations.Label(d.Location));
        if (d.SavedAt is not null) parts.Add($"saved {d.SavedAt}");
        parts.Add(d.LastOpenedAt is null ? "never opened" : $"opened {d.LastOpenedAt}");
        if (d.ReadingProgress > 0) parts.Add($"{Math.Round(d.ReadingProgress * 100)}% read");
        if (d.HighlightCount > 0) parts.Add(d.HighlightCount == 1 ? "1 highlight" : $"{d.HighlightCount} highlights");
        return $"{(d.Title.Length > 0 ? d.Title : "(untitled)")}\n   {string.Join(" · ", parts)}\n   {d.ReaderUrl} (id {d.Id})";
    }
}
