using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Readsmart.Sync;

/// <summary>A run of text that reads as one unit. <see cref="Level"/> is 1 to 6 for a heading, 0 otherwise.</summary>
public readonly record struct TextBlock(string Text, int Level);

/// <summary>Turns a document's HTML into headings and paragraphs, in reading order.</summary>
public static class HtmlText
{
    private static readonly HtmlParser Parser = new();

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "math", "iframe", "object", "button", "input", "select", "nav", "head",
    };

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "body", "center", "dd", "details", "div", "dl", "dt", "fieldset",
        "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "html", "li", "main",
        "ol", "p", "pre", "section", "summary", "table", "tbody", "tfoot", "thead", "tr", "ul",
    };

    public static List<TextBlock> Extract(string html)
    {
        var walker = new Walker();
        using var document = Parser.ParseDocument(html);
        if (document.Body is { } body)
        {
            walker.Visit(body);
            walker.Flush();
        }

        return walker.Found;
    }

    private sealed class Walker
    {
        private readonly StringBuilder _run = new();
        private int _level;

        public List<TextBlock> Found { get; } = [];

        // An explicit stack: feeds contain HTML nested deeply enough to overflow a recursive walk.
        public void Visit(INode root)
        {
            var stack = new Stack<(INode Node, bool Leaving)>();
            stack.Push((root, false));

            while (stack.TryPop(out var step))
            {
                if (step.Leaving)
                {
                    Flush();
                    _level = 0;
                    continue;
                }

                if (step.Node is IText text)
                {
                    Append(text.Data);
                    continue;
                }

                if (step.Node is not IElement element || Skipped.Contains(element.LocalName)) continue;

                if (element.LocalName is "br" or "td" or "th") Append(" ");

                if (Blocks.Contains(element.LocalName))
                {
                    Flush();
                    if (element.LocalName is ['h', >= '1' and <= '6' and var digit]) _level = digit - '0';
                    stack.Push((element, true));
                }

                for (var child = element.LastChild; child is not null; child = child.PreviousSibling)
                {
                    stack.Push((child, false));
                }
            }
        }

        private void Append(string data)
        {
            foreach (var c in data)
            {
                if (char.IsWhiteSpace(c) || c == '\u00a0')
                {
                    if (_run.Length > 0 && _run[^1] != ' ') _run.Append(' ');
                }
                // Zero-width characters, soft hyphens and control characters would split or hide words.
                else if (c is not ('\u200b' or '\u200c' or '\u200d' or '\ufeff' or '\u00ad') && !char.IsControl(c))
                {
                    _run.Append(c);
                }
            }
        }

        public void Flush()
        {
            var text = _run.ToString().Trim();
            _run.Clear();
            if (text.Length > 0) Found.Add(new TextBlock(text, _level));
        }
    }
}
