using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Readsmart.Data;
using Readsmart.Search;
using Readsmart.Web;

namespace Readsmart.Pages;

/// <summary>The right-hand panel: where a document matched, and what was highlighted in it.</summary>
public sealed class DocumentModel(PageUser me, SearchService search, LibraryStore library) : PageModel
{
    public DocumentRow Document { get; private set; } = null!;
    public IReadOnlyList<Snippet> Matches { get; private set; } = [];
    public IReadOnlyList<AnnotationRow> Annotations { get; private set; } = [];

    public IActionResult OnGet(string id, string? q)
    {
        if (library.Document(me.Id, id) is not { } document) return NotFound();

        Document = document;
        if (!string.IsNullOrWhiteSpace(q) && q.Length <= 1000) Matches = search.Within(me.Id, document, q, 8);
        Annotations = library.Annotations(me.Id, document.Rid);
        return Page();
    }
}
