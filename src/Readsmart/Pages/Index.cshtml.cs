using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Readsmart.Data;
using Readsmart.Search;
using Readsmart.Web;

namespace Readsmart.Pages;

/// <summary>The list in the middle: search results, or the newest documents when nothing is typed.</summary>
public sealed record ResultList(string Query, string Location, string Tag, IReadOnlyList<SearchHit> Hits, int Total, int? NextOffset, IndexState State, IReadOnlyList<LocationCount> Elsewhere, TimeSpan? Took = null)
{
    public bool IsSearch => Query.Length > 0;

    public string Url(int? offset = null, string? location = null, string? tag = null, string? query = null)
    {
        var parts = new List<string>();
        void Add(string name, string value)
        {
            if (value.Length > 0) parts.Add($"{name}={Uri.EscapeDataString(value)}");
        }

        Add("q", query ?? Query);
        Add("location", location ?? Location);
        Add("tag", tag ?? Tag);
        if (offset is { } o) parts.Add($"offset={o}");
        return parts.Count == 0 ? "/" : "/?" + string.Join('&', parts);
    }
}

public sealed class IndexModel(PageUser me, SearchService search, LibraryStore library, IndexStatus status, SearchLog searches) : PageModel
{
    private const int PageSize = 25;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Location { get; set; }
    [BindProperty(SupportsGet = true)] public string? Tag { get; set; }
    [BindProperty(SupportsGet = true)] public int Offset { get; set; }

    public ResultList Results { get; private set; } = null!;
    public IReadOnlyList<(string Tag, int Documents)> Tags { get; private set; } = [];
    public string Name => me.Name;
    public string UserId => me.Id;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var user = await me.AccountAsync(ct);
        if (user.TokenState == TokenState.None) return RedirectToPage("/Settings");

        var query = (Q ?? "").Trim();
        if (query.Length > 1000) query = query[..1000];
        var location = Locations.All.Contains(Location) ? Location! : "";
        var filter = new SearchFilter
        {
            Locations = location.Length > 0 ? [location] : [],
            Tags = string.IsNullOrWhiteSpace(Tag) ? [] : [Tag.Trim()],
        };
        var offset = Math.Clamp(Offset, 0, 100_000);
        var state = status.For(user);

        if (query.Length > 0)
        {
            var request = new SearchRequest { Query = query, Filter = filter, Offset = offset, Limit = PageSize, Snippets = 1 };
            var found = search.Search(user.Id, request);
            searches.Record(user, "page", request, found);
            Results = new ResultList(query, location, Tag ?? "", found.Hits, found.Total, found.NextOffset, state, found.Elsewhere, found.Timing.Total);
        }
        else
        {
            var (rows, total) = library.Browse(user.Id, filter, "saved", descending: true, offset, PageSize);
            var next = offset + rows.Count;
            Results = new ResultList("", location, Tag ?? "", [.. rows.Select(r => new SearchHit(r, "", 0, []))], total,
                rows.Count > 0 && next < total ? next : null, state, []);
        }

        // htmx asks for the list alone. A restored page needs all of it.
        Response.Headers.Vary = "HX-Request";
        if (Request.Headers.ContainsKey("HX-Request") && !Request.Headers.ContainsKey("HX-History-Restore-Request"))
        {
            return Partial(offset > 0 ? "_Rows" : "_Results", Results);
        }

        Tags = library.Tags(user.Id, 40);
        return Page();
    }

    /// <summary>The line above the results, refreshed until embeddings finish.</summary>
    public async Task<IActionResult> OnGetProgressAsync(CancellationToken ct) =>
        Partial("_Progress", status.For(await me.AccountAsync(ct)));
}
