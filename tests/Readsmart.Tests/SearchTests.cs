using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Readsmart.Data;
using Readsmart.Embedding;
using Readsmart.Fakes;
using Readsmart.Search;

namespace Readsmart.Tests;

/// <summary>What gets logged and for whom, loading at startup, and the exact-words boost.</summary>
public sealed class SearchTests
{
    private static async Task<TestApp> StartAsync(bool semantic = false, Dictionary<string, string>? settings = null)
    {
        var app = await TestApp.StartAsync(semantic, settings);
        app.Library.Add(new FakeItem { Id = "01wren", Title = "The last voyage of the Wren", Html = "<p>The captain never came home to the lighthouse.</p>" });
        app.Library.Add(new FakeItem { Id = "01loaf", Title = "A patient loaf", Html = "<p>Mix the flour and wait.</p>" });
        await app.ConnectAsync();
        return app;
    }

    private static IEnumerable<string> Logged(TestApp app) => app.Logs.All.Split('\n').Where(l => l.Contains("search {"));

    [Fact]
    public async Task Searches_stay_out_of_the_log_until_debug_mode_is_on()
    {
        await using var app = await StartAsync();
        var browser = await app.SignInAsync();
        await browser.GetAsync("/?q=lighthouse");
        await app.CallAsync("search", new { query = "lighthouse" });
        Assert.DoesNotContain("lighthouse", app.Logs.All);

        Assert.Contains("Debug mode is on", await browser.PostAsync("/settings", "/settings?handler=Debug", new() { ["on"] = "true" }));
        Assert.Contains("Turn off", await browser.GetAsync("/settings"));
        await browser.GetAsync("/?q=lighthouse");
        await app.CallAsync("search", new { query = "lighthouse", locations = new[] { "new" } });
        var lines = Logged(app).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("\"from\":\"page\",\"query\":\"lighthouse\"", lines[0]);
        Assert.Contains("01wren keyword", lines[0]);
        Assert.Contains("\"from\":\"mcp\"", lines[1]);
        // IDs only. A title or a snippet would say what someone reads.
        Assert.DoesNotContain("voyage", app.Logs.All);
        Assert.DoesNotContain("captain", app.Logs.All);

        await browser.PostAsync("/settings", "/settings?handler=Debug", new() { ["on"] = "false" });
        await browser.GetAsync("/?q=lighthouse");
        Assert.Equal(2, Logged(app).Count());
    }

    [Fact]
    public async Task Debug_mode_is_one_persons_own()
    {
        await using var app = await StartAsync();
        app.Fakes.Readwise.Libraries["ben-token"] = new FakeLibrary();
        app.Fakes.Readwise.Libraries["ben-token"].Add(new FakeItem { Id = "01b", Title = "Moths" });
        await app.ConnectAsync("ben", "ben-token");
        await (await app.SignInAsync()).PostAsync("/settings", "/settings?handler=Debug", new() { ["on"] = "true" });

        await app.CallAsync("search", new { query = "moths" }, "ben");
        Assert.Empty(Logged(app));
    }

    [Fact]
    public async Task People_the_deployment_names_are_always_logged()
    {
        await using var app = await StartAsync(settings: new() { ["Readsmart:Search:AlwaysLog:0"] = "ada" });
        await app.CallAsync("search", new { query = "lighthouse" });
        Assert.Single(Logged(app));

        var settings = await (await app.SignInAsync()).GetAsync("/settings");
        Assert.Contains("always log your searches", settings);
        Assert.DoesNotContain("Turn on for 1 hour", settings);
    }

    [Fact]
    public async Task Debug_mode_ends_after_an_hour_and_a_query_cant_forge_a_line()
    {
        await using var app = await StartAsync();
        var clock = new Clock();
        var logs = new LogCapture();
        var log = new SearchLog(new ReadsmartOptions(), clock, new LoggerFactory([logs]).CreateLogger<SearchLog>());
        var user = app.Users.Find("ada")!;
        var request = new SearchRequest { Query = "lighthouse\ninfo: forged" };
        var results = app.Services.GetRequiredService<SearchService>().Search("ada", request);

        log.StartDebug("ada");
        clock.Now += TimeSpan.FromMinutes(59);
        log.Record(user, "page", request, results);
        Assert.Contains("lighthouse\\ninfo: forged", Assert.Single(logs.All.Split('\n')));

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Null(log.DebugUntil("ada"));
        log.Record(user, "page", request, results);
        Assert.Single(logs.All.Split('\n'));
    }

    [Fact]
    public async Task Loading_at_startup_never_keeps_an_older_models_vectors()
    {
        await using var app = await StartAsync(semantic: true);
        var services = app.Services;
        var query = new ConceptEmbedder().EmbedQuery("captain");

        VectorIndex Load(IEmbedder embedder)
        {
            var vectors = new VectorIndex(app.Store);
            new Warmup(app.Users, app.Store, embedder, vectors,
                services.GetRequiredService<SearchService>(), NullLogger<Warmup>.Instance).RunAsync().GetAwaiter().GetResult();
            return vectors;
        }

        Assert.NotEmpty(Load(new ConceptEmbedder()).Search("ada", query, 5, 0.1f));
        Assert.Empty(Load(new NextModel()).Search("ada", query, 5, 0.1f));
    }

    [Fact]
    public async Task Exact_words_count_only_when_the_boost_is_on()
    {
        await using var app = await TestApp.StartAsync();
        app.Library.Add(new FakeItem { Id = "01said", Title = "Dinner", Html = $"<p>So I think we're even, she said. {string.Join(' ', Enumerable.Repeat("Then the talk moved to other things entirely.", 25))}</p>" });
        for (var i = 0; i < 12; i++) app.Library.Add(new FakeItem { Id = $"01even{i:00}", Title = $"Even {i}", Html = "<p>Even numbers. We think even is even; think even.</p>" });
        await app.ConnectAsync();
        var search = app.Services.GetRequiredService<SearchService>();
        int At(string query, double? boost) => search.Search("ada", new SearchRequest { Query = query, Limit = 50, ExactBoost = boost }).Hits.ToList().FindIndex(h => h.Document.Id == "01said");

        Assert.True(At("think we're even", null) >= 8);
        Assert.Equal(At("think we're even", 0), At("think we're even", null));
        Assert.Equal(0, At("think we\u2019re even", 2));
        // Out of order there is nothing exact to find, so nothing may move.
        Assert.Equal(At("even we're think", null), At("even we're think", 2));
    }

    [Fact]
    public async Task The_page_says_how_long_a_search_took()
    {
        await using var app = await StartAsync();
        var browser = await app.SignInAsync();
        Assert.Matches(@"class=""took"">\d+\.\d\d s<", await browser.GetAsync("/?q=lighthouse"));
        Assert.DoesNotContain("class=\"took\"", await browser.GetAsync("/"));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NextModel : IEmbedder
    {
        private readonly ConceptEmbedder _inner = new();
        public bool Available => true;
        public string ModelName => "next";
        public float[][] EmbedPassages(IReadOnlyList<string> texts) => _inner.EmbedPassages(texts);
        public float[] EmbedQuery(string text) => _inner.EmbedQuery(text);
    }
}
