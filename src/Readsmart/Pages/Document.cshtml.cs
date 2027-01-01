using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Readsmart.Data;
using Readsmart.Readwise;
using Readsmart.Search;
using Readsmart.Web;

namespace Readsmart.Pages;

/// <summary>The right-hand panel: where a document matched, and what was highlighted in it.</summary>
public sealed class DocumentModel(PageUser me, SearchService search, LibraryStore library, UserStore users, ReadwiseClient readwise) : PageModel
{
    public DocumentRow Document { get; private set; } = null!;
    public IReadOnlyList<Snippet> Matches { get; private set; } = [];
    public IReadOnlyList<AnnotationRow> Annotations { get; private set; } = [];

    /// <summary>False for a Kindle book, say, where Readwise has the highlights and nothing else.</summary>
    public bool HasText => Readable(Document);

    public IActionResult OnGet(string id, string? q)
    {
        if (library.Document(me.Id, id) is not { } document) return NotFound();

        Document = document;
        if (!string.IsNullOrWhiteSpace(q) && q.Length <= 1000) Matches = search.Within(me.Id, document, q, 8);
        Annotations = library.Annotations(me.Id, document.Rid);
        return Page();
    }

    /// <summary>
    /// The document as Markdown. The index keeps plain text, without the links, lists and emphasis,
    /// so this converts the HTML that Readwise has. When it can't, the answer is a line to show.
    /// </summary>
    public async Task<IActionResult> OnGetMarkdownAsync(string id, CancellationToken ct)
    {
        if (library.Document(me.Id, id) is not { } document || !Readable(document)) return Problem(404, "There's no text to share for this document.");

        const string rejected = "Readwise no longer accepts your token. Save a new one in Settings.";
        if (users.Find(me.Id)?.TokenState != TokenState.Ok || users.ReadwiseToken(me.Id) is not { } token) return Problem(502, rejected);

        try
        {
            return await readwise.HtmlAsync(token, document.Id, ct) is { } html
                ? Content(Markdown.Of(document, html), "text/markdown; charset=utf-8")
                : Problem(404, "Readwise doesn't have this document's text any more.");
        }
        catch (ReadwiseTokenRejectedException)
        {
            await users.TokenRejectedAsync(me.Id, CancellationToken.None);
            return Problem(502, rejected);
        }
        catch (ReadwiseRateLimitedException e)
        {
            return Problem(503, e.Message);
        }
        catch (Exception e) when (e is ReadwiseException or HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return Problem(502, "Readwise couldn't be reached. Try again in a minute.");
        }
    }

    private static bool Readable(DocumentRow d) => d.Source == "reader" && d.PassageCount > 0;

    private ContentResult Problem(int status, string message) => new() { StatusCode = status, ContentType = "text/plain; charset=utf-8", Content = message };
}
