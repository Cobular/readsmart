using System.Net;
using Readsmart.Fakes;

namespace Readsmart.Tests;

public sealed class WriteTests : IAsyncLifetime
{
    private TestApp _app = null!;
    private FakeLibrary Library => _app.Library;
    private IEnumerable<string> Writes => _app.Fakes.Readwise.Calls.Where(c => !c.StartsWith("GET", StringComparison.Ordinal));

    public async ValueTask InitializeAsync()
    {
        _app = await TestApp.StartAsync();
        for (var i = 0; i < 60; i++)
        {
            Library.Add(new FakeItem
            {
                Id = $"01feed{i:00}",
                Title = $"Feed item {i}",
                Location = "feed",
                Category = "rss",
                Progress = i < 55 ? 1 : 0.2,
                Tags = ["news"],
                Html = $"<p>Entry {i}: the kettle sang.</p>",
                SavedAt = DateTimeOffset.UtcNow.AddDays(-i),
                UpdatedAt = DateTimeOffset.UtcNow.AddDays(-i - 1),
            });
        }

        _app.Fakes.Readwise.PageSize = 100;
        await _app.ConnectAsync();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task A_filter_previews_first_then_applies()
    {
        var filter = new { locations = new[] { "feed" }, finished = true };
        var preview = await _app.CallAsync("update_documents", new { filter, location = "archive" });
        Assert.True((bool)preview.Data["dry_run"]!);
        Assert.Equal(55, (int)preview.Data["changed"]!);
        Assert.Empty(Writes);

        var wrong = await _app.CallAsync("update_documents", new { filter, location = "archive", dry_run = false, expected_count = 54 });
        Assert.True(wrong.IsError);
        Assert.Empty(Writes);

        var done = await _app.CallAsync("update_documents", new { filter, location = "archive", dry_run = false, expected_count = 55 });
        Assert.False(done.IsError, done.Text);
        Assert.Equal(55, (int)done.Data["changed"]!);
        Assert.Equal(2, Writes.Count());
        Assert.Equal(55, Library.Items.Values.Count(i => i.Location == "archive"));
        // Searchable under its new location without waiting for a sync.
        Assert.Equal(55, (int)(await _app.CallAsync("browse", new { locations = new[] { "archive" } })).Data["total"]!);

        var again = await _app.CallAsync("update_documents", new { filter, location = "archive", dry_run = false });
        Assert.Equal(0, (int)again.Data["matched"]!);
    }

    [Fact]
    public async Task Tag_edits_keep_tags_added_in_reader_since_the_last_sync()
    {
        var item = Library.Items["01feed03"];
        item.Tags = ["news", "just-added"];
        item.UpdatedAt = DateTimeOffset.UtcNow;
        var answer = await _app.CallAsync("update_documents", new { ids = new[] { item.Id }, add_tags = new[] { "keep" }, remove_tags = new[] { "NEWS" } });
        Assert.False(answer.IsError, answer.Text);
        Assert.Equal(["just-added", "keep"], item.Tags.Order());
        Assert.Equal([item.Id], (await _app.CallAsync("browse", new { tags = new[] { "keep", "just-added" } })).Ids);
    }

    [Fact]
    public async Task Notes_seen_and_progress()
    {
        var answer = await _app.CallAsync("update_documents", new { ids = new[] { "01feed01" }, note = "Ask Mara about umbrage.", seen = true, reading_progress = 0.5 });
        Assert.False(answer.IsError, answer.Text);
        var item = Library.Items["01feed01"];
        Assert.Equal(("Ask Mara about umbrage.", 0.5, true), (item.Notes, item.Progress, item.Opened is not null));
        Assert.Equal(["01feed01"], (await _app.CallAsync("search", new { query = "umbrage" })).Ids);
        Assert.Contains("01feed01", (await _app.CallAsync("browse", new { opened = true })).Ids);
        Assert.False((await _app.CallAsync("update_documents", new { ids = new[] { "01feed01" }, note = "" })).IsError);
        Assert.Equal("", item.Notes);
        Assert.Empty((await _app.CallAsync("search", new { query = "umbrage" })).Ids);
    }

    [Fact]
    public async Task Refuses_what_it_cant_do_and_changes_nothing()
    {
        foreach (var bad in new object[]
        {
            new { ids = new[] { "01feed01" }, location = "shortlist" },
            new { ids = new[] { "01feed01" }, location = "attic" },
            new { ids = new[] { "01feed01" } },
            new { location = "archive" },
            new { filter = new { }, location = "archive", dry_run = false },
            new { ids = new[] { "01feed01" }, filter = new { finished = true }, location = "archive" },
            new { ids = new[] { "01feed01", "01feed02" }, note = "same for both" },
            new { ids = new[] { "01feed01", "nope" }, location = "archive" },
            new { ids = new[] { "01feed01" }, reading_progress = 2 },
        })
        {
            var answer = await _app.CallAsync("update_documents", bad);
            Assert.True(answer.IsError, $"{bad}: {answer.Text}");
        }

        Assert.Empty(Writes);
    }

    [Fact]
    public async Task A_misspelt_argument_isnt_silently_dropped()
    {
        // "older_than" isn't a filter. Ignoring it would widen what gets changed.
        var nested = await _app.CallAsync("update_documents", new { filter = new { finished = true, older_than = "1y" }, location = "archive", dry_run = false });
        Assert.True(nested.IsError);
        Assert.Contains("saved_before", nested.Text);
        Assert.True((await _app.CallAsync("browse", new { older_than = "1y" })).IsError);
        var type = await _app.CallAsync("browse", new { limit = "plenty" });
        Assert.True(type.IsError);
        TestContext.Current.TestOutputHelper!.WriteLine(type.Text);
        Assert.Empty(Writes);
    }

    [Fact]
    public async Task What_readwise_refuses_stays_unchanged_here()
    {
        Library.Items.TryRemove("01feed10", out _);
        var some = await _app.CallAsync("update_documents", new { ids = new[] { "01feed10", "01feed11" }, location = "later" });
        Assert.Equal((1, 1), ((int)some.Data["changed"]!, (int)some.Data["failed"]!));
        Assert.Equal(["01feed11"], (await _app.CallAsync("browse", new { locations = new[] { "later" } })).Ids);

        _app.Fakes.Readwise.Failures.Enqueue(("/v3/update/", HttpStatusCode.InternalServerError, 0));
        Assert.True((await _app.CallAsync("update_documents", new { ids = new[] { "01feed12" }, location = "later" })).IsError);
        _app.Fakes.Readwise.Failures.Enqueue(("/v3/update/", HttpStatusCode.TooManyRequests, 45));
        var limited = await _app.CallAsync("update_documents", new { ids = new[] { "01feed12" }, location = "later" });
        Assert.True(limited.IsError);
        Assert.Contains("45 seconds", limited.Text);
        Assert.Equal(["01feed11"], (await _app.CallAsync("browse", new { locations = new[] { "later" } })).Ids);
    }

    [Fact]
    public async Task Saves_a_page_and_a_highlight()
    {
        var page = await _app.CallAsync("save", new { url = "https://pages.example/marmalade", title = "On marmalade", tags = new[] { "food" }, location = "later" });
        Assert.False(page.IsError, page.Text);
        var id = (string)page.Data["id"]!;
        Assert.Equal([id], (await _app.CallAsync("search", new { query = "marmalade" })).Ids);
        Assert.True((bool)(await _app.CallAsync("save", new { url = "https://pages.example/marmalade" })).Data["already_existed"]!);

        var highlight = await _app.CallAsync("save", new { document_id = "01feed05", passage = "the kettle sang", note = "lovely verb, obstreperous" });
        Assert.False(highlight.IsError, highlight.Text);
        Assert.Equal(["01feed05"], (await _app.CallAsync("search", new { query = "obstreperous" })).Ids);

        var missing = await _app.CallAsync("save", new { document_id = "01feed05", passage = "words that aren't there" });
        Assert.True(missing.IsError);
        Assert.Contains("exactly", missing.Text);
        Assert.True((await _app.CallAsync("save", new { url = "file:///etc/passwd" })).IsError);
        Assert.True((await _app.CallAsync("save")).IsError);
    }

    [Fact]
    public async Task Deleting_takes_two_steps()
    {
        var ask = await _app.CallAsync("delete_document", new { id = "01feed20" });
        Assert.False((bool)ask.Data["deleted"]!);
        Assert.True(Library.Items.ContainsKey("01feed20"));

        var done = await _app.CallAsync("delete_document", new { id = "01feed20", confirm = true });
        Assert.True((bool)done.Data["deleted"]!);
        Assert.False(Library.Items.ContainsKey("01feed20"));
        Assert.True((await _app.CallAsync("get_document", new { id = "01feed20" })).IsError);
    }
}
