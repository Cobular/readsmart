using System.Text;

namespace Readsmart.Sync;

/// <param name="Heading">The heading in force where the passage starts.</param>
/// <param name="Overlap">How many leading characters repeat the end of the previous passage.</param>
public sealed record Chunk(string Text, string Heading, int Overlap, int Tokens);

/// <summary>Cuts text at headings and paragraphs into passages of about 300 to 500 tokens.</summary>
public static class Chunker
{
    private const int Target = 400;
    private const int Max = 480;
    private const int OverlapTokens = 45;

    /// <summary>A section shorter than this shares a passage with the next one.</summary>
    private const int MinSection = 120;

    public static List<Chunk> Split(IEnumerable<TextBlock> blocks)
    {
        var chunks = new List<Chunk>();
        var current = new StringBuilder();
        var tokens = 0;
        var overlap = 0;
        var heading = "";
        var startHeading = "";

        void Emit(bool carryOver)
        {
            var text = current.ToString().Trim();
            current.Clear();
            var emitted = tokens;
            tokens = 0;

            // Nothing beyond the repeated tail is not a passage.
            if (text.Length <= overlap)
            {
                overlap = 0;
                return;
            }

            chunks.Add(new Chunk(text, startHeading, overlap, emitted));
            overlap = 0;
            startHeading = heading;

            if (carryOver && Tail(text) is { Length: > 0 } tail)
            {
                current.Append(tail).Append("\n\n");
                overlap = current.Length;
                tokens = EstimateTokens(tail);
            }
        }

        void Add(string text)
        {
            var size = EstimateTokens(text);
            if (tokens > 0 && tokens + size > Max) Emit(carryOver: true);
            if (current.Length > 0 && !EndsWithBreak(current)) current.Append("\n\n");
            current.Append(text);
            tokens += size;
            if (tokens >= Target) Emit(carryOver: true);
        }

        foreach (var block in blocks)
        {
            if (block.Level > 0)
            {
                if (tokens >= MinSection) Emit(carryOver: false);
                heading = block.Text;
                if (current.Length == overlap) startHeading = heading;
                Add(new string('#', block.Level) + " " + block.Text);
                continue;
            }

            foreach (var piece in SplitLong(block.Text))
            {
                Add(piece);
            }
        }

        Emit(carryOver: false);
        return chunks;
    }

    /// <summary>
    /// A cheap stand-in for the real tokenizer, close enough to size passages. Scripts written
    /// without spaces run near one token a character.
    /// </summary>
    public static int EstimateTokens(string text)
    {
        var ascii = 0;
        foreach (var c in text)
        {
            if (c < 0x250) ascii++;
        }

        return (int)Math.Ceiling(ascii / 4.2 + (text.Length - ascii) * 0.8);
    }

    private static bool EndsWithBreak(StringBuilder text) => text.Length >= 2 && text[^1] == '\n' && text[^2] == '\n';

    /// <summary>The last sentence or two, whole, or nothing if the last sentence is long.</summary>
    private static string Tail(string text)
    {
        var lastBreak = text.LastIndexOf("\n\n", StringComparison.Ordinal);
        var paragraph = lastBreak < 0 ? text : text[(lastBreak + 2)..];
        if (paragraph.StartsWith('#')) return "";

        var tail = "";
        foreach (var sentence in Sentences(paragraph).AsEnumerable().Reverse())
        {
            var longer = sentence + tail;
            if (EstimateTokens(longer) > OverlapTokens) break;
            tail = longer;
        }

        return tail.Trim();
    }

    private static IEnumerable<string> SplitLong(string text)
    {
        if (EstimateTokens(text) <= Target)
        {
            yield return text;
            yield break;
        }

        var part = new StringBuilder();
        foreach (var sentence in Sentences(text).SelectMany(SplitWords))
        {
            if (part.Length > 0 && EstimateTokens(part.ToString()) + EstimateTokens(sentence) > Target - OverlapTokens)
            {
                yield return part.ToString().Trim();
                part.Clear();
            }

            part.Append(sentence);
        }

        if (part.Length > 0) yield return part.ToString().Trim();
    }

    /// <summary>For a "sentence" with no full stops, such as a transcript or a data dump.</summary>
    private static IEnumerable<string> SplitWords(string sentence)
    {
        const int limit = 1200;
        var start = 0;
        while (sentence.Length - start > limit)
        {
            var cut = sentence.LastIndexOf(' ', start + limit, limit);
            cut = cut <= start ? start + limit : cut + 1;
            if (char.IsLowSurrogate(sentence[cut])) cut--;
            yield return sentence[start..cut];
            start = cut;
        }

        yield return sentence[start..];
    }

    /// <summary>Pieces that concatenate back to <paramref name="text"/>.</summary>
    private static List<string> Sentences(string text)
    {
        var sentences = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length - 1; i++)
        {
            var ends = text[i] is '.' or '!' or '?' or '\u2026' && text[i + 1] is ' ' or '\n'
                || text[i] is '\u3002' or '\uff01' or '\uff1f';
            if (!ends) continue;

            var end = text[i + 1] is ' ' or '\n' ? i + 2 : i + 1;
            sentences.Add(text[start..end]);
            start = end;
            i = end - 1;
        }

        if (start < text.Length) sentences.Add(text[start..]);
        return sentences;
    }
}
