using System.Net;
using Readsmart.Data;
using ReverseMarkdown;

namespace Readsmart.Web;

/// <summary>A document as a Markdown file: its title, who wrote it and where, then its text.</summary>
public static class Markdown
{
    private static readonly Config Rules = new()
    {
        Flavor = Config.MarkdownFlavor.GitHub,
        // GitHub's flavour allows HTML, so bold and links would otherwise stay as tags.
        CommonMarkUseHtmlInlineTags = false,
        Tags = { Unknown = Config.UnknownTagsOption.Bypass },
        // Pictures written into the page itself would fill the file with their data.
        Images = { Base64Handling = Config.Base64ImageHandling.Skip },
        Links = { WhitelistedSchemes = { "http", "https", "mailto" } },
        Html = { ExcludeSelectors = { "script", "style", "noscript", "template", "svg", "iframe", "object", "button", "input", "select", "nav" } },
        // Without escaping, a paragraph that starts "1." or "#" turns into a list or a heading.
        Formatting = { EscapeLineStarts = true, RemoveComments = true, OutputLineEnding = "\n" },
    };

    public static string Of(DocumentRow d, string html)
    {
        var title = Convert($"<h1>{WebUtility.HtmlEncode(Display.Title(d))}</h1>");
        var from = string.Join(" · ", new[] { Convert(WebUtility.HtmlEncode(d.Author)), d.SourceUrl is { } url ? $"<{new Uri(url).AbsoluteUri}>" : "" }.Where(p => p.Length > 0));
        var text = Convert(html);
        // Many articles open with their own title. Once is enough.
        if (text == title || text.StartsWith(title + "\n", StringComparison.Ordinal)) text = text[title.Length..].TrimStart();

        return string.Join("\n\n", new[] { title, from, text }.Where(p => p.Length > 0)) + "\n";
    }

    private static string Convert(string html) => new Converter(Rules).Convert(html).Trim();

    /// <summary>The title, without what Windows, macOS or a phone won't have in a file's name.</summary>
    public static string FileName(DocumentRow d)
    {
        var name = string.Concat(Display.Title(d).Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? ' ' : c));
        name = string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // By whole characters, so a cut can't leave half an emoji.
        name = string.Concat(System.Globalization.StringInfo.GetTextElementEnumerator(name).Elements().Take(80)).Trim(' ', '.');
        return (name.Length > 0 ? name : "Untitled") + ".md";
    }

    private static IEnumerable<string> Elements(this System.Globalization.TextElementEnumerator elements)
    {
        while (elements.MoveNext()) yield return elements.GetTextElement();
    }
}
