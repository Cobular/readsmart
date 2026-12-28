using System.Globalization;
using System.Text.Json;
using Readsmart.Data;

namespace Readsmart.Search;

/// <summary>
/// Scores search against real questions with known answers, so a ranking change is judged by
/// numbers. The questions say what someone reads, so they are piped in and never kept here:
/// <code>kubectl exec -i -n readsmart deploy/readsmart -- dotnet Readsmart.dll eval &lt; questions.json</code>
/// </summary>
public sealed class Evaluation(UserStore users, LibraryStore library, SearchService search, ReadsmartOptions options)
{
    /// <param name="Ask">What to search for.</param>
    /// <param name="Expect">Any one of these is a right answer: part of a title, a document ID or a source URL.</param>
    /// <param name="Vague">True for "the thing about…" questions that share few words with the answer.</param>
    /// <param name="Top">When set, the default search must rank the answer this high, or the run fails.</param>
    public sealed record Question(string Ask, string[] Expect, bool Vague = false, int? Top = null);

    private const int Depth = 50;
    private static readonly SearchMode[] Modes = [SearchMode.Keyword, SearchMode.Semantic, SearchMode.Auto];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <returns>0 when every <see cref="Question.Top"/> held, 1 when one didn't, 2 when the run couldn't start.</returns>
    public int Run(TextReader input, TextWriter output, string? userName)
    {
        List<Question>? questions;
        try
        {
            questions = JsonSerializer.Deserialize<List<Question>>(input.ReadToEnd(), Json);
        }
        catch (JsonException error)
        {
            output.WriteLine($"The questions aren't valid JSON: {error.Message}");
            return 2;
        }

        if (questions is not { Count: > 0 } || questions.Any(q => string.IsNullOrWhiteSpace(q.Ask) || q.Expect is not { Length: > 0 }))
        {
            output.WriteLine("""Pipe in a JSON list like [{"ask": "…", "expect": ["part of a title"], "vague": true, "top": 3}].""");
            return 2;
        }

        var matching = users.All().Where(u => userName is null || string.Equals(u.Name, userName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching is not [var user])
        {
            output.WriteLine("Name one person with --user: " + string.Join(", ", users.All().Select(u => u.Name)));
            return 2;
        }

        var passages = library.CountPassages(user.Id, options.Embedding.FullText);
        var size = new DirectoryInfo(options.DataDir).EnumerateFiles("readsmart.db*").Sum(f => f.Length) / 1e6;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{passages.Embedded:N0} of {passages.Total:N0} passages embedded, {size:N0} MB on disk"));
        output.WriteLine();
        output.WriteLine("keyword semantic default");

        var failed = false;
        var ranks = new List<(Question Question, int?[] Ranks)>();
        foreach (var question in questions)
        {
            var found = Modes.Select(mode => Rank(user.Id, question, mode)).ToArray();
            var missed = question.Top is { } top && !(found[^1] <= top);
            failed |= missed;
            ranks.Add((question, found));
            output.WriteLine($"{Show(found[0]),7} {Show(found[1]),8} {Show(found[2]),7}  {question.Ask}{(missed ? $"  <- should be in the top {question.Top}" : "")}");
        }

        output.WriteLine();
        Recall("all", ranks);
        Recall("vague", ranks.Where(r => r.Question.Vague).ToList());
        return failed ? 1 : 0;

        void Recall(string name, List<(Question, int?[] Ranks)> set)
        {
            if (set.Count == 0) return;
            var scores = Modes.Select((mode, i) => $"{(mode == SearchMode.Auto ? "default" : mode.ToString().ToLowerInvariant())} {set.Count(r => r.Ranks[i] <= 5)}/{set.Count}");
            output.WriteLine($"recall@5, {name}: {string.Join(", ", scores)}");
        }
    }

    private int? Rank(string userId, Question question, SearchMode mode)
    {
        var hits = search.Search(userId, new SearchRequest { Query = question.Ask, Mode = mode, Limit = Depth, Snippets = 0 }).Hits;
        for (var i = 0; i < hits.Count; i++)
        {
            var document = hits[i].Document;
            if (question.Expect.Any(e => document.Id == e || document.SourceUrl == e || document.Title.Contains(e, StringComparison.OrdinalIgnoreCase))) return i + 1;
        }

        return null;
    }

    private static string Show(int? rank) => rank?.ToString(CultureInfo.InvariantCulture) ?? "-";
}
