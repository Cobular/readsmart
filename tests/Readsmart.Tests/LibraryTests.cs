using System.Net;
using System.Text.Json.Nodes;
using Readsmart.Fakes;

namespace Readsmart.Tests;

/// <summary>Sync and the reading tools, end to end: fake Readwise in, MCP answers out.</summary>
public sealed class LibraryTests : IAsyncLifetime
{
    private TestApp _app = null!;
    private FakeLibrary Library => _app.Library;

    public async ValueTask InitializeAsync()
    {
        _app = await TestApp.StartAsync(semantic: true);
        Seed(Library);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static DateTimeOffset Ago(double days) => DateTimeOffset.UtcNow.AddDays(-days);

    private static void Seed(FakeLibrary library)
    {
        library.Add(new FakeItem
        {
            Id = "01bread",
            Title = "A patient loaf",
            Author = "Mara Quill",
            Site = "crumbjournal.example",
            Location = "later",
            Tags = ["Cooking", "weekend"],
            Summary = "On slow fermentation.",
            SavedAt = Ago(3),
            UpdatedAt = Ago(3),
            Opened = Ago(2),
            Progress = 0.4,
            Published = Ago(400),
            Html = "<h1>Starting</h1><p>Mix the flour and leave the sourdough overnight.</p><h2>Baking day</h2><p>The oven should be fierce. Caf\u00e9 bakers call this the zephyrine stage.</p><script>alert('no')</script>",
        });
        library.Add(new FakeItem { Id = "01hl", ParentId = "01bread", Category = "highlight", Location = null, Content = "leave the sourdough overnight", Notes = "try with rye", UpdatedAt = Ago(2) });
        library.Add(new FakeItem
        {
            Id = "01ship",
            Title = "The last voyage of the Wren",
            Author = "Tobias Fenn",
            Site = "saltpapers.example",
            Location = "archive",
            SavedAt = Ago(30),
            UpdatedAt = Ago(30),
            Html = "<p>The captain left harbour at dawn, and the ship was never seen again.</p>",
        });
        library.Add(new FakeItem
        {
            Id = "01feed",
            Title = "Telescope news",
            Author = "Ines Okoro",
            Site = "skyletter.example",
            Category = "rss",
            Location = "feed",
            SavedAt = Ago(1),
            UpdatedAt = Ago(1),
            Html = "<p>A new galaxy catalogue is out, quokkas not included.</p>",
        });
        for (var i = 0; i < 24; i++)
        {
            library.Add(new FakeItem { Id = $"01fill{i:00}", Title = $"Filler number {i}", Location = "feed", Category = "rss", SavedAt = Ago(40 + i), UpdatedAt = Ago(40 + i), Html = $"<p>Plain filler text, entry {i}.</p>" });
        }

        library.Books.Add(new JsonObject
        {
            ["user_book_id"] = 77,
            ["is_deleted"] = false,
            ["title"] = "Imaginary Orchards",
            ["readable_title"] = "Imaginary Orchards",
            ["author"] = "P. Lorne",
            ["source"] = "kindle",
            ["category"] = "books",
            ["readwise_url"] = "https://readwise.io/bookreview/77",
            ["book_tags"] = new JsonArray(),
            ["_updated"] = Ago(9).ToString("o"),
            ["highlights"] = new JsonArray(new JsonObject { ["id"] = 501, ["text"] = "Pruning is a conversation with next year.", ["note"] = "", ["is_deleted"] = false, ["is_discard"] = false, ["tags"] = new JsonArray(), ["highlighted_at"] = Ago(9).ToString("o"), ["readwise_url"] = "https://readwise.io/open/501" }),
        });
    }

    [Fact]
    public async Task Lists_the_eight_tools_with_schemas()
    {
        var tools = (await TestApp.ResultAsync(await _app.McpAsync(_app.Fakes.Authentik.Token())))["tools"]!.AsArray();
        Assert.Equal(["browse", "delete_document", "find_similar", "get_document", "index_status", "save", "search", "update_documents"],
            tools.Select(t => (string)t!["name"]!).Order());
        foreach (var tool in tools)
        {
            Assert.NotNull(tool!["outputSchema"]?["properties"]);
            Assert.NotNull(tool["annotations"]?["readOnlyHint"]);
            Assert.Equal("object", (string?)tool["inputSchema"]!["type"]);
        }

        var search = tools.Single(t => (string)t!["name"]! == "search")!;
        Assert.Equal(["query"], search["inputSchema"]!["required"]!.AsArray().Select(r => (string)r!));
        Assert.NotNull(search["outputSchema"]!["properties"]!["next_cursor"]);
        var delete = tools.Single(t => (string)t!["name"]! == "delete_document")!;
        Assert.True((bool)delete["annotations"]!["destructiveHint"]!);
        var update = tools.Single(t => (string)t!["name"]! == "update_documents")!;
        Assert.Contains("saved_before", update["inputSchema"]!.ToJsonString());
    }

    [Fact]
    public async Task Introduces_itself()
    {
        var result = await TestApp.ResultAsync(await _app.McpAsync(_app.Fakes.Authentik.Token(), "initialize",
            new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } }));
        Assert.Equal("readwise-search-mcp", (string?)result["serverInfo"]!["name"]);
        Assert.Equal("Readwise Search MCP", (string?)result["serverInfo"]!["title"]);
        Assert.NotEmpty((string)result["instructions"]!);
    }

    [Fact]
    public async Task Before_connecting_tools_point_at_the_settings_page()
    {
        var answer = await _app.CallAsync("search", new { query = "bread" });
        Assert.True(answer.IsError);
        Assert.Contains("https://localhost/settings", answer.Text);
    }

    [Fact]
    public async Task Searches_titles_text_highlights_and_other_sources()
    {
        await _app.ConnectAsync();
        async Task<string?> First(string query) => (await _app.CallAsync("search", new { query, mode = "keyword" })).Ids.FirstOrDefault();

        Assert.Equal("01bread", await First("patient loaf"));
        Assert.Equal("01bread", await First("mara quill"));
        Assert.Equal("01bread", await First("zephyrine"));
        Assert.Equal("01bread", await First("rye"));
        Assert.Equal("01bread", await First("cafe bakers"));
        Assert.Equal("01ship", await First("\"never seen again\""));
        Assert.Equal("01feed", await First("quokka"));
        Assert.Equal("01ship", await First("tobia fen"));
        var kindle = await _app.CallAsync("search", new { query = "pruning conversation" });
        Assert.Equal("readwise", (string?)kindle.Data["results"]![0]!["location"]);
        Assert.Empty((await _app.CallAsync("search", new { query = "alert", mode = "keyword" })).Ids);
    }

    [Fact]
    public async Task Meaning_finds_what_words_dont()
    {
        await _app.ConnectAsync();
        var answer = await _app.CallAsync("search", new { query = "sailing boat" });
        Assert.Equal("01ship", answer.Ids[0]);
        Assert.Equal("semantic", (string?)answer.Data["results"]![0]!["match"]);
        Assert.DoesNotContain("01ship", (await _app.CallAsync("search", new { query = "sailing boat", mode = "keyword" })).Ids);
        Assert.Equal("both", (string?)(await _app.CallAsync("search", new { query = "sourdough" })).Data["results"]![0]!["match"]);

        Library.Add(new FakeItem { Id = "01twin", Title = "Baking bread", Html = "<p>Flour, yeast, and a sourdough loaf.</p>" });
        await _app.DeltaAsync();
        await _app.EmbeddedAsync();
        Assert.Equal("01twin", (await _app.CallAsync("find_similar", new { id = "01bread" })).Ids[0]);
    }

    [Fact]
    public async Task Says_what_it_searched_and_where_else_to_look()
    {
        await _app.ConnectAsync();
        var answer = await _app.CallAsync("search", new { query = "zephyrine", locations = new[] { "archive" } });
        Assert.Empty(answer.Ids);
        Assert.Equal("later", (string?)answer.Data["near_matches"]![0]!["location"]);
        Assert.Contains("1 docs", answer.Text);
        Assert.Contains("Later", answer.Text);

        var found = await _app.CallAsync("search", new { query = "zephyrine" });
        Assert.Contains("**zephyrine**", found.Text);
        Assert.Contains("28 docs", found.Text);
    }

    [Fact]
    public async Task Hostile_queries_are_just_words()
    {
        await _app.ConnectAsync();
        foreach (var query in new[] { "\"", "a AND", "NEAR(", "title:x*", "'; DROP TABLE documents;--", "-", "* OR 1", "\u0000", "(((", "日本語", "🙂" })
        {
            var answer = await _app.CallAsync("search", new { query });
            Assert.False(answer.IsError, $"{query}: {answer.Text}");
        }
    }

    [Fact]
    public async Task Filters_and_pages()
    {
        await _app.ConnectAsync();
        Assert.Equal(["01bread"], (await _app.CallAsync("browse", new { tags = new[] { "cooking" } })).Ids);
        Assert.Equal(["01bread"], (await _app.CallAsync("browse", new { opened = true })).Ids);
        Assert.Equal(["01feed", "01bread"], (await _app.CallAsync("browse", new { saved_after = "7d" })).Ids);
        Assert.Equal(["01bread"], (await _app.CallAsync("browse", new { saved_after = "7d", locations = new[] { "library" } })).Ids);
        Assert.Equal(["01bread"], (await _app.CallAsync("browse", new { has_highlights = true, locations = new[] { "inbox", "later" } })).Ids);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await _app.CallAsync("browse", new { limit = 10, cursor });
            seen.AddRange(page.Ids);
            cursor = (string?)page.Data["next_cursor"];
        }
        while (cursor is not null);
        Assert.Equal(28, seen.Count);
        Assert.Equal(28, seen.Distinct().Count());

        var first = await _app.CallAsync("browse", new { limit = 10 });
        var misused = await _app.CallAsync("browse", new { limit = 10, sort = "opened", cursor = (string?)first.Data["next_cursor"] });
        Assert.True(misused.IsError);
        foreach (var bad in new object[] { new { locations = new[] { "attic" } }, new { saved_after = "yesterdayish" }, new { category = new[] { "podcast?" } } })
        {
            Assert.True((await _app.CallAsync("browse", bad)).IsError);
        }
    }

    [Fact]
    public async Task Reads_a_document_in_parts()
    {
        await _app.ConnectAsync();
        var answer = await _app.CallAsync("get_document", new { id = "https://read.readwise.io/new/read/01bread" });
        Assert.Contains("Mix the flour", (string)answer.Data["text"]!);
        Assert.DoesNotContain("alert(", (string)answer.Data["text"]!);
        Assert.Equal("try with rye", (string?)answer.Data["highlights"]![0]!["note"]);
        Assert.Null(answer.Data["next"]);

        var outline = await _app.CallAsync("get_document", new { id = "01bread", part = "outline" });
        Assert.Equal(["Starting", "Baking day"], outline.Data["outline"]!.AsArray().Select(o => (string)o!["heading"]!));

        var words = string.Join(' ', Enumerable.Range(0, 6000).Select(i => i % 12 == 11 ? $"w{i}." : $"w{i}"));
        Library.Add(new FakeItem { Id = "01long", Title = "Long", Html = $"<p>{words}</p>" });
        await _app.DeltaAsync();
        var text = "";
        int? next = 1;
        for (var calls = 0; next is { } from && calls < 60; calls++)
        {
            var page = await _app.CallAsync("get_document", new { id = "01long", from_passage = from, max_tokens = 1500 });
            text += " " + (string)page.Data["text"]!;
            next = (int?)page.Data["next"];
            if (next is { } n) text = $"{text}";
        }

        // Every word, in order. A page may repeat the last sentence of the one before.
        var numbers = System.Text.RegularExpressions.Regex.Matches(text, @"w(\d+)").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.Equal(6000, numbers.Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 6000), numbers.Distinct());
        Assert.InRange(numbers.Count, 6000, 6900);
    }

    [Fact]
    public async Task A_delta_brings_edits_and_a_sweep_brings_deletions()
    {
        await _app.ConnectAsync();
        var ship = Library.Items["01ship"];
        ship.Html = "<p>Rewritten with the word marzipan.</p>";
        ship.Location = "later";
        ship.UpdatedAt = DateTimeOffset.UtcNow;
        Library.Items.TryRemove("01feed", out _);
        Library.Items.TryRemove("01hl", out _);

        await _app.DeltaAsync();
        Assert.Equal(["01ship"], (await _app.CallAsync("search", new { query = "marzipan", mode = "keyword" })).Ids);
        Assert.Empty((await _app.CallAsync("search", new { query = "\"left harbour at dawn\"" })).Ids);
        Assert.Contains("01feed", (await _app.CallAsync("search", new { query = "quokka", mode = "keyword" })).Ids);

        // Everything but the two that are gone; rows seen moments ago are left for the next sweep.
        await Task.Delay(1100);
        await _app.SweepAsync();
        Assert.Empty((await _app.CallAsync("search", new { query = "quokka", mode = "keyword" })).Ids);
        Assert.Empty((await _app.CallAsync("search", new { query = "rye", mode = "keyword" })).Ids);
        var status = await _app.CallAsync("index_status");
        Assert.Equal(27, (int)status.Data["documents"]!);
        // Kindle highlights aren't in Reader's listing, and must survive it.
        Assert.Equal(1, (int)status.Data["highlights"]!);
    }

    [Fact]
    public async Task A_sweep_whose_listing_fell_short_deletes_nothing()
    {
        await _app.ConnectAsync();
        await Task.Delay(1100);
        foreach (var id in Library.Items.Keys.Where(k => k.StartsWith("01fill", StringComparison.Ordinal))) _app.Fakes.Readwise.MissingFromListing.Add(id);
        await Assert.ThrowsAsync<Readsmart.Readwise.ReadwiseException>(() => _app.SweepAsync());
        Assert.Equal(28, _app.Store.CountByLocation("ada").Sum(l => l.Documents));
    }

    [Fact]
    public async Task Sync_waits_out_rate_limits_and_outages()
    {
        _app.Fakes.Readwise.Failures.Enqueue(("/v3/list/", HttpStatusCode.TooManyRequests, 1));
        _app.Fakes.Readwise.Failures.Enqueue(("/v3/list/", HttpStatusCode.BadGateway, 0));
        await _app.ConnectAsync();
        Assert.Equal(28, _app.Store.CountByLocation("ada").Sum(l => l.Documents));
    }

    [Fact]
    public async Task A_revoked_token_leaves_a_searchable_index_that_says_its_stale()
    {
        await _app.ConnectAsync();
        _app.Fakes.Readwise.Libraries.TryRemove("ada-token", out _);
        var write = await _app.CallAsync("update_documents", new { ids = new[] { "01ship" }, location = "later" });
        Assert.True(write.IsError);
        Assert.Contains("settings", write.Text);

        var search = await _app.CallAsync("search", new { query = "zephyrine" });
        Assert.Equal("01bread", search.Ids[0]);
        Assert.NotNull(search.Data["searched"]!["warning"]);
        Assert.Equal("rejected", (string?)(await _app.CallAsync("index_status")).Data["readwise_token"]);
    }

    [Fact]
    public async Task People_never_see_each_other()
    {
        var bens = _app.Fakes.Readwise.Libraries["ben-token"] = new FakeLibrary();
        bens.Add(new FakeItem { Id = "01ben", Title = "Ben's private bread notes", Html = "<p>Sourdough with xanthan.</p>" });
        // The same article, saved by both.
        bens.Add(new FakeItem { Id = "01bread", Title = "Ben's copy", Html = "<p>Something else.</p>", Tags = ["bens"] });
        await _app.ConnectAsync();
        await _app.ConnectAsync("ben", "ben-token");

        Assert.Equal(["01ben"], (await _app.CallAsync("search", new { query = "xanthan" }, "ben")).Ids.Take(1));
        foreach (var mode in new[] { "auto", "keyword", "semantic" })
        {
            Assert.DoesNotContain("01ben", (await _app.CallAsync("search", new { query = "sourdough xanthan private", mode })).Ids);
            Assert.DoesNotContain("01ship", (await _app.CallAsync("search", new { query = "ship harbour captain", mode }, "ben")).Ids);
        }

        Assert.True((await _app.CallAsync("get_document", new { id = "01ben" })).IsError);
        Assert.True((await _app.CallAsync("find_similar", new { id = "01ben" })).IsError);
        Assert.True((await _app.CallAsync("update_documents", new { ids = new[] { "01ben" }, location = "archive" })).IsError);
        Assert.True((await _app.CallAsync("delete_document", new { id = "01ben", confirm = true })).IsError);
        Assert.Equal("Ben's copy", (string?)(await _app.CallAsync("get_document", new { id = "01bread" }, "ben")).Data["document"]!["title"]);
        Assert.Equal("A patient loaf", (string?)(await _app.CallAsync("get_document", new { id = "01bread" })).Data["document"]!["title"]);
        Assert.Empty((await _app.CallAsync("browse", new { tags = new[] { "bens" } })).Ids);
        Assert.Equal(2, (int)(await _app.CallAsync("index_status", null, "ben")).Data["documents"]!);
        Assert.DoesNotContain("ada-token", _app.Logs.All);
        Assert.DoesNotContain("zephyrine", _app.Logs.All);
        Assert.DoesNotContain("xanthan", _app.Logs.All);
    }
}
