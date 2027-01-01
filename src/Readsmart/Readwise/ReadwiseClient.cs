using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Readsmart.Readwise;

public class ReadwiseException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Readwise answered 401 or 403: the token is wrong or was revoked.</summary>
public sealed class ReadwiseTokenRejectedException() : ReadwiseException("Readwise no longer accepts this token.", HttpStatusCode.Unauthorized);

public sealed class ReadwiseRateLimitedException(TimeSpan retryAfter)
    : ReadwiseException($"Readwise's rate limit was reached. Try again in {Math.Ceiling(retryAfter.TotalSeconds)} seconds.", HttpStatusCode.TooManyRequests)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Keeps this app under Readwise's limits: one limiter per token and endpoint family, which
/// is how Readwise counts. Shared by every client, so sync and tool calls draw on the same one.
/// </summary>
public sealed class ReadwiseLimits
{
    private readonly ConcurrentDictionary<(int Token, string Family), RateLimiter> _limiters = new();

    public RateLimiter For(string token, string family, int perMinute) =>
        _limiters.GetOrAdd((token.GetHashCode(StringComparison.Ordinal), family), _ => new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = perMinute,
            Window = TimeSpan.FromSeconds(61),
            SegmentsPerWindow = 12,
            QueueLimit = 1000,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        }));
}

/// <summary>
/// Readwise's public API. The token is an argument to every call, so a client can't be left
/// holding the wrong person's.
/// </summary>
/// <remarks>
/// Messages in the exceptions here can reach a log or an agent, so they name the call and the
/// status and never the response body, which can quote a document.
/// </remarks>
public sealed class ReadwiseClient(HttpClient http, ReadwiseLimits limits, ILogger<ReadwiseClient> logger, TimeProvider clock)
{
    /// <summary>Longer than this and a tool call reports the limit rather than waiting on it.</summary>
    private static readonly TimeSpan InteractiveWait = TimeSpan.FromSeconds(8);

    public async Task<bool> ValidateTokenAsync(string token, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "api/v2/auth/", token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return true;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return false;
        throw Failure(response, "checking the token");
    }

    public Task<ReaderPage> ListAsync(string token, string? pageCursor, string? updatedAfter, bool withHtml, CancellationToken ct)
    {
        var query = new List<string>();
        if (pageCursor is not null) query.Add("pageCursor=" + Uri.EscapeDataString(pageCursor));
        if (updatedAfter is not null) query.Add("updatedAfter=" + Uri.EscapeDataString(updatedAfter));
        if (withHtml) query.Add("withHtmlContent=true");
        return SyncGetAsync<ReaderPage>(token, "list", 20, "api/v3/list/", query, ct);
    }

    public async Task<ReaderItem?> GetAsync(string token, string id, bool withHtml, CancellationToken ct)
    {
        var query = new List<string> { "id=" + Uri.EscapeDataString(id) };
        if (withHtml) query.Add("withHtmlContent=true");
        return (await SyncGetAsync<ReaderPage>(token, "list", 20, "api/v3/list/", query, ct)).Results.FirstOrDefault(r => r.Id == id);
    }

    /// <summary>One document's HTML, for someone who is waiting on it. Null when Readwise has none.</summary>
    public async Task<string?> HtmlAsync(string token, string id, CancellationToken ct)
    {
        using var response = await InteractiveAsync(token, "list", 20, () =>
            Request(HttpMethod.Get, $"api/v3/list/?id={Uri.EscapeDataString(id)}&withHtmlContent=true", token), ct);
        if (!response.IsSuccessStatusCode) throw Failure(response, "reading the document");

        var page = await response.Content.ReadFromJsonAsync<ReaderPage>(ct);
        return page?.Results.FirstOrDefault(r => r.Id == id) is { } item && (item.HtmlContent ?? item.Content) is { Length: > 0 } html ? html : null;
    }

    public Task<ExportPage> ExportAsync(string token, string? pageCursor, string? updatedAfter, CancellationToken ct)
    {
        var query = new List<string>();
        if (pageCursor is not null) query.Add("pageCursor=" + Uri.EscapeDataString(pageCursor));
        if (updatedAfter is not null)
        {
            query.Add("updatedAfter=" + Uri.EscapeDataString(updatedAfter));
            query.Add("includeDeleted=true");
        }

        return SyncGetAsync<ExportPage>(token, "export", 120, "api/v2/export/", query, ct);
    }

    public async Task UpdateAsync(string token, string id, DocumentPatch patch, CancellationToken ct)
    {
        using var response = await InteractiveAsync(token, "update", 50, () =>
            Request(HttpMethod.Patch, $"api/v3/update/{Uri.EscapeDataString(id)}/", token, JsonContent.Create(patch)), ct);
        if (!response.IsSuccessStatusCode) throw Failure(response, "updating the document");
    }

    /// <summary>At most 50 per call. Some can fail while others succeed.</summary>
    public async Task<List<BulkResult>> BulkUpdateAsync(string token, IReadOnlyList<(string Id, DocumentPatch Patch)> updates, CancellationToken ct)
    {
        var items = updates.Select(u =>
        {
            var node = JsonSerializer.SerializeToNode(u.Patch)!.AsObject();
            node["id"] = u.Id;
            return node;
        }).ToList();

        using var response = await InteractiveAsync(token, "bulk", 20, () =>
            Request(HttpMethod.Patch, "api/v3/bulk_update/", token, JsonContent.Create(new { updates = items })), ct);
        if (!response.IsSuccessStatusCode) throw Failure(response, "updating the documents");

        var body = await response.Content.ReadFromJsonAsync<BulkResponse>(ct);
        return body?.Results ?? [];
    }

    public async Task<(SavedDocument Saved, bool Existed)> SaveAsync(string token, object body, CancellationToken ct)
    {
        using var response = await InteractiveAsync(token, "save", 50, () =>
            Request(HttpMethod.Post, "api/v3/save/", token, JsonContent.Create(body)), ct);
        if (!response.IsSuccessStatusCode) throw Failure(response, "saving");

        var saved = await response.Content.ReadFromJsonAsync<SavedDocument>(ct)
            ?? throw new ReadwiseException("Readwise accepted the save but returned no document ID.");
        return (saved, response.StatusCode == HttpStatusCode.OK);
    }

    /// <summary>False when Readwise had no such document.</summary>
    public async Task<bool> DeleteAsync(string token, string id, CancellationToken ct)
    {
        using var response = await InteractiveAsync(token, "delete", 20, () =>
            Request(HttpMethod.Delete, $"api/v3/delete/{Uri.EscapeDataString(id)}/", token), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode) throw Failure(response, "deleting the document");
        return true;
    }

    /// <summary>For the sync worker: waits out rate limits and retries passing failures.</summary>
    private async Task<T> SyncGetAsync<T>(string token, string family, int perMinute, string path, List<string> query, CancellationToken ct)
    {
        var url = query.Count == 0 ? path : path + "?" + string.Join('&', query);

        for (var attempt = 1; ; attempt++)
        {
            using var lease = await limits.For(token, family, perMinute).AcquireAsync(1, ct);

            TimeSpan wait;
            try
            {
                using var request = Request(HttpMethod.Get, url, token);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(ct)
                        ?? throw new ReadwiseException($"Readwise returned an empty {family} page.");
                }

                var limited = response.StatusCode == HttpStatusCode.TooManyRequests;
                if (!limited && ((int)response.StatusCode < 500 || attempt >= 5))
                {
                    throw Failure(response, $"reading {path}");
                }

                wait = limited ? RetryAfter(response) : TimeSpan.FromSeconds(Math.Pow(2, attempt));
                logger.LogInformation("Readwise answered {Status} on {Family}; retrying in {Seconds:0}s",
                    (int)response.StatusCode, family, wait.TotalSeconds);
            }
            catch (HttpRequestException e) when (attempt < 5)
            {
                wait = TimeSpan.FromSeconds(Math.Pow(2, attempt));
                logger.LogInformation("Readwise {Family} request failed ({Error}); retrying in {Seconds:0}s",
                    family, e.HttpRequestError, wait.TotalSeconds);
            }

            await Task.Delay(wait, clock, ct);
        }
    }

    /// <summary>For a tool call: waits briefly on a rate limit, then says how long to wait.</summary>
    private async Task<HttpResponseMessage> InteractiveAsync(string token, string family, int perMinute, Func<HttpRequestMessage> make, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using (var lease = limits.For(token, family, perMinute).AttemptAcquire())
            {
                if (!lease.IsAcquired) throw new ReadwiseRateLimitedException(TimeSpan.FromSeconds(30));
            }

            using var request = make();
            var response = await http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

            var wait = RetryAfter(response);
            response.Dispose();
            if (attempt > 1 || wait > InteractiveWait) throw new ReadwiseRateLimitedException(wait);
            await Task.Delay(wait, clock, ct);
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", token);
        return request;
    }

    private TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - clock.GetUtcNow() : TimeSpan.FromSeconds(60));
        return TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 1, 600));
    }

    private static ReadwiseException Failure(HttpResponseMessage response, string doing) => response.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ReadwiseTokenRejectedException(),
        _ => new ReadwiseException($"Readwise answered {(int)response.StatusCode} while {doing}.", response.StatusCode),
    };

    private sealed record BulkResponse([property: System.Text.Json.Serialization.JsonPropertyName("results")] List<BulkResult> Results);
}
