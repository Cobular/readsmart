using System.Diagnostics;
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

    /// <param name="Exact">Also try this <see cref="SearchOptions.ExactBoost"/>, beside the current ranking.</param>
    /// <param name="Sample">Also make up this many searches of each kind from the library itself.</param>
    public sealed record Settings(string? User = null, double? Exact = null, int Sample = 0)
    {
        /// <summary>Null when the arguments make no sense.</summary>
        public static Settings? Parse(string[] args)
        {
            var settings = new Settings();
            for (var i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length) return null;
                var value = args[i + 1];
                switch (args[i])
                {
                    case "--user":
                        settings = settings with { User = value };
                        break;
                    case "--exact" when double.TryParse(value, CultureInfo.InvariantCulture, out var boost) && boost > 0:
                        settings = settings with { Exact = boost };
                        break;
                    case "--sample" when int.TryParse(value, CultureInfo.InvariantCulture, out var count) && count > 0:
                        settings = settings with { Sample = count };
                        break;
                    default:
                        return null;
                }
            }

            return settings;
        }
    }

    private sealed record Way(string Name, SearchMode Mode, double? Exact = null)
    {
        public List<double> Times { get; } = [];
    }

    private const int Depth = 50;

    /// <summary>What an agent sees unless it asks for more.</summary>
    private const int Shown = 8;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <returns>0 when every <see cref="Question.Top"/> held, 1 when one didn't, 2 when the run couldn't start.</returns>
    public int Run(TextReader input, TextWriter output, Settings settings)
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

        var matching = users.All().Where(u => settings.User is null || string.Equals(u.Name, settings.User, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching is not [var user])
        {
            output.WriteLine("Name one person with --user: " + string.Join(", ", users.All().Select(u => u.Name)));
            return 2;
        }

        var passages = library.CountPassages(user.Id, options.Embedding.FullText);
        var size = new DirectoryInfo(options.DataDir).EnumerateFiles("readsmart.db*").Sum(f => f.Length) / 1e6;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{passages.Embedded:N0} of {passages.Total:N0} passages embedded, {size:N0} MB on disk"));
        output.WriteLine();

        var current = new Way("default", SearchMode.Auto);
        var trial = settings.Exact is { } boost ? new Way("trial", SearchMode.Auto, boost) : null;
        List<Way> ways = [new("keyword", SearchMode.Keyword), new("semantic", SearchMode.Semantic), current];
        if (trial is not null) ways.Add(trial);
        // Load everything first, so the first search's wait isn't counted as a search time.
        search.Search(user.Id, new SearchRequest { Query = "warm up" });
        output.WriteLine(string.Join(' ', ways.Select(w => $"{w.Name,8}")));

        var failed = false;
        var ranks = new List<(Question Question, int?[] Ranks)>();
        foreach (var question in questions)
        {
            var found = ways.Select(way => Rank(user.Id, question, way)).ToArray();
            var missed = question.Top is { } top && !(found[2] <= top);
            failed |= missed;
            ranks.Add((question, found));
            output.WriteLine($"{string.Join(' ', found.Select(r => $"{Show(r),8}"))}  {question.Ask}{(missed ? $"  <- should be in the top {question.Top}" : "")}");
        }

        output.WriteLine();
        Recall("all", ranks);
        Recall("vague", ranks.Where(r => r.Question.Vague).ToList());

        if (settings.Sample > 0)
        {
            // Totals only: these come from the library, so the searches themselves stay out of the output.
            output.WriteLine();
            output.WriteLine($"made-up searches with the answer in the top {Shown}:");
            foreach (var (name, made) in MakeUp(user.Id, settings.Sample)) Compare(name, made);
        }

        output.WriteLine();
        foreach (var way in ways)
        {
            var times = way.Times.Order().ToList();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{way.Name,8}: median {times[times.Count / 2]:0} ms, slowest 5% over {times[(int)(times.Count * 0.95)]:0} ms, {times.Count} searches"));
        }

        return failed ? 1 : 0;

        void Recall(string name, List<(Question, int?[] Ranks)> set)
        {
            if (set.Count == 0) return;
            var scores = ways.Select((way, i) => $"{way.Name} {set.Count(r => r.Ranks[i] <= 5)}/{set.Count}");
            output.WriteLine($"recall@5, {name}: {string.Join(", ", scores)}");
        }

        void Compare(string name, List<Question> made)
        {
            if (made.Count == 0) return;
            var before = made.Select(q => Rank(user.Id, q, current) <= Shown).ToList();
            var line = $"{name}: default {before.Count(b => b)}/{made.Count}";
            if (trial is not null)
            {
                var after = made.Select(q => Rank(user.Id, q, trial) <= Shown).ToList();
                line += $", trial {after.Count(a => a)}/{made.Count}, lost {before.Zip(after).Count(p => p is (true, false))}, gained {before.Zip(after).Count(p => p is (false, true))}";
            }

            output.WriteLine(line);
        }
    }

    /// <summary>
    /// Searches whose answers are known because they're made from the answers. Half keep the
    /// words in order, which an exact boost should help, and half don't, which it mustn't hurt.
    /// </summary>
    private IEnumerable<(string Name, List<Question> Questions)> MakeUp(string userId, int count)
    {
        var (titles, highlights) = library.Sample(userId, count);
        yield return ("titles", Make(titles, words => words));
        yield return ("titles, words reversed", Make(titles, words => [.. words.Reverse()]));
        yield return ("highlights, five words in a row", Make(highlights, words => [.. words.Skip(words.Length / 3).Take(5)]));
        yield return ("highlights, five longest words", Make(highlights, words => [.. words.OrderByDescending(w => w.Length).Take(5)]));

        static List<Question> Make(List<(string Id, string Text)> from, Func<string[], string[]> pick) =>
            [.. from.Select(s => (s.Id, Words: s.Text.Replace('"', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Where(s => s.Words.Length >= 3)
                .Select(s => new Question(string.Join(' ', pick(s.Words)), [s.Id]))];
    }

    private int? Rank(string userId, Question question, Way way)
    {
        var started = Stopwatch.GetTimestamp();
        var hits = search.Search(userId, new SearchRequest { Query = question.Ask, Mode = way.Mode, Limit = Depth, Snippets = 0, ExactBoost = way.Exact }).Hits;
        way.Times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        for (var i = 0; i < hits.Count; i++)
        {
            var document = hits[i].Document;
            if (question.Expect.Any(e => document.Id == e || document.SourceUrl == e || document.Title.Contains(e, StringComparison.OrdinalIgnoreCase))) return i + 1;
        }

        return null;
    }

    private static string Show(int? rank) => rank?.ToString(CultureInfo.InvariantCulture) ?? "-";
}
