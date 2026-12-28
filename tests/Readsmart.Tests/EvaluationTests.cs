using Microsoft.Extensions.DependencyInjection;
using Readsmart.Fakes;
using Readsmart.Search;

namespace Readsmart.Tests;

public sealed class EvaluationTests
{
    [Fact]
    public async Task Scores_questions_against_the_library()
    {
        await using var app = await TestApp.StartAsync(semantic: true);
        app.Library.Add(new FakeItem { Id = "01wren", Title = "The last voyage of the Wren", Html = "<p>The captain never came home.</p>" });
        app.Library.Add(new FakeItem { Id = "01loaf", Title = "A patient loaf", Html = "<p>Mix the flour and wait.</p>" });
        await app.ConnectAsync();
        var evaluation = app.Services.GetRequiredService<Evaluation>();

        var output = new StringWriter();
        var code = evaluation.Run(new StringReader("""[{"ask": "captain", "expect": ["last voyage"], "top": 1}, {"ask": "zzyzx", "expect": ["01loaf"], "vague": true}]"""), output, new());
        Assert.Equal(0, code);
        Assert.Matches(@"\b1 .*captain", output.ToString());
        Assert.Contains("recall@5, all: keyword 1/2", output.ToString());
        Assert.Contains("recall@5, vague: keyword 0/1", output.ToString());

        output = new StringWriter();
        Assert.Equal(1, evaluation.Run(new StringReader("""[{"ask": "captain", "expect": ["patient loaf"], "top": 1}]"""), output, new()));
        Assert.Contains("should be in the top 1", output.ToString());

        output = new StringWriter();
        Assert.Equal(0, evaluation.Run(new StringReader("""[{"ask": "captain", "expect": ["last voyage"]}]"""), output, Evaluation.Settings.Parse(["--exact", "2", "--sample", "5"])!));
        Assert.Contains("trial 1/1", output.ToString());
        Assert.Contains("titles: default 2/2, trial 2/2, lost 0, gained 0", output.ToString());
        // Made-up searches are the library's own words, so only their totals are shown.
        Assert.DoesNotContain("patient", output.ToString());
        Assert.Null(Evaluation.Settings.Parse(["--exact", "lots"]));
        Assert.Null(Evaluation.Settings.Parse(["--user"]));

        Assert.Equal(2, evaluation.Run(new StringReader("not json"), new StringWriter(), new()));
        Assert.Equal(2, evaluation.Run(new StringReader("""[{"ask": "x", "expect": ["y"]}]"""), new StringWriter(), new("nobody")));
    }
}
