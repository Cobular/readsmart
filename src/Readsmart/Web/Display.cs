using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using Readsmart.Data;
using Readsmart.Search;

namespace Readsmart.Web;

/// <summary>How the pages word and mark things.</summary>
public static class Display
{
    /// <summary>Encodes first and marks second, so nothing in a document can become markup.</summary>
    public static IHtmlContent Marked(Snippet snippet) => new HtmlString(HtmlEncoder.Default
        .Encode(snippet.Text)
        .Replace(HtmlEncoder.Default.Encode(Snippet.Open.ToString()), "<mark>")
        .Replace(HtmlEncoder.Default.Encode(Snippet.Close.ToString()), "</mark>"));

    public static string Title(DocumentRow d) => d.Title.Length > 0 ? d.Title : "Untitled";

    public static string? Date(string? stored) => Timestamps.Parse(stored) is { } date
        ? date.ToString(date.Year == DateTime.UtcNow.Year ? "MMM d" : "MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)
        : null;

    /// <summary>"site · author · reading time", leaving out what's missing or repeated.</summary>
    public static IEnumerable<string> Byline(DocumentRow d)
    {
        if (d.Site.Length > 0) yield return d.Site;
        if (d.Author.Length > 0 && d.Author != d.Site) yield return d.Author;
        if (!string.IsNullOrEmpty(d.ReadingTime)) yield return d.ReadingTime;
    }

    public static string Match(string match) => match switch { "both" => "Keyword + meaning", "semantic" => "Meaning", _ => "Keyword" };

    /// <summary>A width class. The CSP allows no inline styles, so widths come from the stylesheet in twentieths.</summary>
    public static string Width(double fraction) => $"w{(int)Math.Round(Math.Clamp(fraction, 0, 1) * 20) * 5}";

    public static string Initial(DocumentRow d) => (d.Site + d.Title).FirstOrDefault(char.IsLetterOrDigit) is var c and not '\0' ? char.ToUpperInvariant(c).ToString() : "·";
}
