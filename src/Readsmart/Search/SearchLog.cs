using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Readsmart.Data;

namespace Readsmart.Search;

/// <summary>
/// Writes searches to the log, but only for people who agreed: those the deployment names in
/// <see cref="SearchOptions.AlwaysLog"/>, and anyone who turned on debug mode in the last hour.
/// Results are recorded by ID and never by title or text.
/// </summary>
public sealed class SearchLog(ReadsmartOptions options, TimeProvider clock, ILogger<SearchLog> logger)
{
    public static readonly TimeSpan DebugPeriod = TimeSpan.FromHours(1);
    private const int Shown = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Still escapes line breaks, so a query can't forge a log line.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // In memory on purpose: a restart can only turn logging off.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _debug = new();

    public bool Always(UserAccount user) =>
        options.Search.AlwaysLog.Any(who => who == user.Id || string.Equals(who, user.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>When debug mode ends, or null when it's off.</summary>
    public DateTimeOffset? DebugUntil(string userId) =>
        _debug.TryGetValue(userId, out var until) && until > clock.GetUtcNow() ? until : null;

    public void StartDebug(string userId) => _debug[userId] = clock.GetUtcNow() + DebugPeriod;

    public void StopDebug(string userId) => _debug.TryRemove(userId, out _);

    /// <param name="from">Where the search came from: "page" or "mcp".</param>
    public void Record(UserAccount user, string from, SearchRequest request, SearchResults results)
    {
        if (!Always(user) && DebugUntil(user.Id) is null) return;

        logger.LogInformation("search {Search}", JsonSerializer.Serialize(new
        {
            User = user.Id.Length > 8 ? user.Id[..8] : user.Id,
            From = from,
            request.Query,
            Mode = request.Mode.ToString().ToLowerInvariant(),
            Filters = request.Filter.IsEmpty ? null : request.Filter.Describe(),
            Offset = request.Offset == 0 ? (int?)null : request.Offset,
            Ms = (int)results.Timing.Total.TotalMilliseconds,
            KeywordMs = (int)results.Timing.Keyword.TotalMilliseconds,
            SemanticMs = (int)results.Timing.Semantic.TotalMilliseconds,
            results.Total,
            Top = results.Hits.Take(Shown).Select(h => $"{h.Document.Id} {h.Match}"),
        }, Json));
    }
}
