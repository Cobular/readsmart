using System.Globalization;
using System.Text;

namespace Readsmart.Search;

/// <summary>What someone typed, split into quoted phrases and words, as FTS5 expressions.</summary>
public sealed class QueryText
{
    // Left out of keyword matching: they're in nearly every passage, and "the thing I read
    // about" shouldn't rank by how often a page says "about".
    private static readonly HashSet<string> Stopwords =
    [
        "a", "about", "all", "an", "and", "any", "are", "as", "at", "be", "been", "but", "by", "can", "did", "do", "does", "for",
        "from", "had", "has", "have", "he", "her", "his", "how", "i", "if", "in", "into", "is", "it", "its", "me", "my", "of", "on",
        "or", "our", "she", "so", "some", "that", "the", "their", "them", "then", "there", "these", "they", "this", "those", "to",
        "was", "we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "would", "you", "your",
    ];

    public string Original { get; }
    public IReadOnlyList<string> Phrases { get; }
    public IReadOnlyList<string> Words { get; }

    private readonly List<string> _inOrder;

    private QueryText(string original, List<string> phrases, List<string> words, List<string> inOrder)
    {
        _inOrder = inOrder;
        Original = original;
        Phrases = phrases;
        Words = words;
    }

    public bool IsEmpty => Phrases.Count == 0 && Words.Count == 0;

    public static QueryText Parse(string query)
    {
        query = query.Trim();
        var phrases = new List<string>();
        var loose = new StringBuilder();
        var parts = query.Replace('\u201c', '"').Replace('\u201d', '"').Split('"');
        for (var i = 0; i < parts.Length; i++)
        {
            // Text after an unclosed quote is ordinary words.
            var quoted = i % 2 == 1 && i < parts.Length - 1;
            var tokens = Tokens(parts[i]);
            if (quoted && tokens.Count > 1) phrases.Add(string.Join(' ', tokens));
            else if (quoted && tokens.Count == 1) phrases.Add(tokens[0]);
            else loose.Append(parts[i]).Append(' ');
        }

        var inOrder = Tokens(loose.ToString());
        var all = inOrder.Distinct().ToList();
        var words = all.Where(w => !Stopwords.Contains(w)).ToList();
        // "The Who" is all stopwords, and still a search.
        return new QueryText(query, phrases, words.Count == 0 && phrases.Count == 0 ? all : words, inOrder);
    }

    /// <summary>Runs of letters and digits, as FTS5's tokenizer sees them. This also strips its syntax.</summary>
    private static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                current.Append(Rune.ToLowerInvariant(rune).ToString());
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>
    /// Any word may match, and BM25 ranks rare words and fuller matches first. Quoted phrases
    /// must match.
    /// </summary>
    public string Match(bool prefixes = false)
    {
        var words = Words.Select(w => prefixes && w.Length >= 4 ? $"\"{w}\"*" : $"\"{w}\"").ToList();
        if (Phrases.Count == 0) return string.Join(" OR ", words);

        var phrases = Phrases.Select(p => $"\"{p}\"").ToList();
        var required = string.Join(" AND ", phrases);
        // The first phrase again on the right makes the words optional while they still score.
        return words.Count == 0 ? required : $"({required}) AND ({phrases[0]} OR {string.Join(" OR ", words)})";
    }

    /// <summary>
    /// The whole query as one phrase, small words included, as if it had been quoted. Null when
    /// it has quotes already or is a single word.
    /// </summary>
    public string? Exact() => Phrases.Count > 0 || _inOrder.Count < 2 ? null : $"\"{string.Join(' ', _inOrder)}\"";

    /// <summary>
    /// For the trigram index: each word's three-letter pieces, any of which may match. A typo
    /// spoils a few and leaves the rest. Null when no word is long enough.
    /// </summary>
    public string? TrigramMatch()
    {
        var pieces = LongWords().SelectMany(Trigrams).Distinct().Select(t => $"\"{t}\"").ToList();
        return pieces.Count == 0 ? null : string.Join(" OR ", pieces);
    }

    private IEnumerable<string> LongWords() => Words.Concat(Phrases.SelectMany(p => p.Split(' '))).Where(w => w.Length >= 4);

    /// <summary>
    /// The share of a query word's trigrams found in one word of <paramref name="text"/>, for
    /// the best-matching pair. "Krriss" against "Sam Kriss" scores high; chance overlaps don't.
    /// </summary>
    public double TrigramSimilarity(string text)
    {
        var candidates = Tokens(text).Where(t => t.Length >= 3).Select(t => (Word: t, Set: Trigrams(t).ToHashSet())).ToList();
        var best = 0.0;
        foreach (var word in LongWords())
        {
            var wanted = Trigrams(word).ToHashSet();
            foreach (var (candidate, set) in candidates)
            {
                if (candidate.Contains(word, StringComparison.Ordinal)) return 1;
                var shared = wanted.Count(set.Contains);
                best = Math.Max(best, 2.0 * shared / (wanted.Count + set.Count));
            }
        }

        return best;
    }

    private static IEnumerable<string> Trigrams(string word)
    {
        for (var i = 0; i + 3 <= word.Length; i++) yield return word.Substring(i, 3);
    }
}
