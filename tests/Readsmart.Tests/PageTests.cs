using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Readsmart.Data;
using Readsmart.Fakes;

namespace Readsmart.Tests;

public sealed partial class PageTests : IAsyncLifetime
{
    private TestApp _app = null!;

    public async ValueTask InitializeAsync()
    {
        _app = await TestApp.StartAsync();
        for (var i = 0; i < 30; i++)
        {
            _app.Library.Add(new FakeItem { Id = $"01doc{i:00}", Title = $"Paper {i}", Site = "papers.example", Location = i % 2 == 0 ? "new" : "feed", Tags = i == 0 ? ["odd & end"] : [], Html = $"<p>Body {i} mentions a lantern.</p>", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) });
        }

        _app.Library.Add(new FakeItem { Id = "01evil", Title = "<img src=x onerror=alert(1)>", Site = "<b>site</b>", ImageUrl = "javascript:alert(1)", Html = "<p>A lantern &lt;script&gt;alert(1)&lt;/script&gt; grotto</p>" });
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static Dictionary<string, string> Form(params (string, string)[] fields) => fields.ToDictionary(f => f.Item1, f => f.Item2);

    private async Task<Browser> ConnectedAsync()
    {
        var browser = await _app.SignInAsync();
        var page = await browser.PostAsync("/settings", "/settings?handler=Connect", Form(("token", " ada-token ")));
        Assert.Contains("Readwise is connected", page);
        await TestApp.UntilAsync(() => _app.Users.Find("ada")!.Backfill == BackfillState.Done);
        return browser;
    }

    [Fact]
    public async Task Connecting_checks_the_token_and_imports()
    {
        var browser = await _app.SignInAsync();
        await browser.GetAsync("/");
        Assert.Equal("/settings", browser.Path);
        Assert.Contains("accept that token", await browser.PostAsync("/settings", "/settings?handler=Connect", Form(("token", "wrong"))));
        Assert.Equal(TokenState.None, _app.Users.Find("ada")!.TokenState);

        browser = await ConnectedAsync();
        var page = await browser.GetAsync("/");
        Assert.Equal("/", browser.Path);
        Assert.Contains("Paper 1", page);
        Assert.DoesNotContain("ada-token", await browser.GetAsync("/settings"));
        Assert.DoesNotContain("ada-token", _app.Logs.All);
    }

    [Fact]
    public async Task The_token_is_encrypted_on_disk()
    {
        await ConnectedAsync();
        var bytes = Directory.EnumerateFiles(_app.Data, "readsmart.db*").SelectMany(ReadLive).ToArray();
        Assert.True(bytes.Length > 1000);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("ada-token"u8));
    }

    /// <summary>File.ReadAllBytes asks for a lock, which fails if SQLite is writing just then.</summary>
    private static byte[] ReadLive(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }

    [Fact]
    public async Task Searches_filters_and_pages()
    {
        var browser = await ConnectedAsync();
        var page = await browser.GetAsync("/?q=lantern&location=feed");
        Assert.Contains("<mark>lantern</mark>", page);
        Assert.Contains("15 matches in Feed", page);
        Assert.DoesNotContain("lantern", _app.Logs.All);
        Assert.Equal(15, Row().Count(page));

        var first = await browser.GetAsync("/?q=lantern");
        Assert.Equal(25, Row().Count(first));
        Assert.Contains("offset=25", first);

        var request = new HttpRequestMessage(HttpMethod.Get, "/?q=lantern&offset=25");
        request.Headers.Add("HX-Request", "true");
        var more = await (await browser.App.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<html", more);
        Assert.Equal(6, Row().Count(more));

        Assert.Contains("No match", await browser.GetAsync("/?q=grotto&location=feed"));
        Assert.Equal(1, Row().Count(await browser.GetAsync("/?tag=odd%20%26%20end")));
        Assert.Contains("Matching passages", await browser.GetAsync("/document/01doc03?q=lantern"));
        await browser.GetAsync("/document/none-such");
        Assert.Equal(HttpStatusCode.NotFound, browser.Status);
    }

    /// <summary>The browser keeps past searches, and only shows them to whoever the page says is signed in.</summary>
    [Fact]
    public async Task The_page_says_whose_search_history_to_show()
    {
        _app.Fakes.Readwise.Libraries["ben-token"] = new FakeLibrary();
        await _app.ConnectAsync("ben", "ben-token");
        Assert.Contains("data-user=\"ada\"", await (await ConnectedAsync()).GetAsync("/"));
        Assert.Contains("data-user=\"ben\"", await (await _app.SignInAsync("ben")).GetAsync("/"));
    }

    [Fact]
    public async Task Documents_cant_inject_markup()
    {
        var browser = await ConnectedAsync();
        foreach (var path in new[] { "/?q=grotto", "/document/01evil?q=grotto", "/?q=%22%3E%3Cscript%3Ealert(1)%3C/script%3E" })
        {
            var page = await browser.GetAsync(path);
            Assert.DoesNotContain("<img src=x", page);
            Assert.DoesNotContain("<script>alert", page);
            Assert.DoesNotContain("<b>site", page);
            Assert.DoesNotContain("src=\"javascript:", page);
        }

        var response = await browser.App.GetAsync("/");
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", policy);
        Assert.DoesNotContain("unsafe", policy);
        // The policy blocks inline code and styles, so the pages must have none.
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotMatch("style=\"|<style|<script>|\\son[a-z]+=\"", html);
    }

    [Fact]
    public async Task A_document_can_be_taken_away_as_Markdown()
    {
        _app.Library.Add(new FakeItem
        {
            Id = "01tides",
            Title = "Tides: a \"short\" history?",
            Author = "N. Hall_",
            SourceUrl = "https://tides.example/a_b?c=1&d=2",
            Notes = "Private thought",
            Html = """
                <div><h1>Tides: a "short" history?</h1><p>Some <b>bold</b> and a <a href="https://moon.example/x_y">link</a>.</p>
                <ul><li>Sun</li><li>Moon</li></ul><pre><code>high &lt; low</code></pre><p>1. Not a list</p>
                <p><a href="javascript:alert(1)">Click</a><img src="data:image/png;base64,AAAA"></p><script>alert(2)</script></div>
                """,
        });
        _app.Library.Add(new FakeItem { Id = "01tides-a", ParentId = "01tides", Category = "highlight", Location = null, Content = "Some bold", Notes = "Another private thought" });
        _app.Library.Add(new FakeItem { Id = "01empty", Title = "Nothing in it", SourceUrl = "mailto:someone@letters.example" });
        var browser = await ConnectedAsync();

        var panel = WebUtility.HtmlDecode(await browser.GetAsync("/document/01tides"));
        Assert.Contains("data-url=\"https://tides.example/a_b?c=1&d=2\"", panel);
        Assert.Contains("data-download=\"Tides a short history.md\"", panel);
        Assert.Contains("data-markdown=\"/document/01tides?handler=markdown\"", panel);

        var response = await browser.App.GetAsync("/document/01tides?handler=markdown");
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""
            # Tides: a "short" history?

            N. Hall\_ · <https://tides.example/a_b?c=1&d=2>

            Some **bold** and a [link](https://moon.example/x_y).

            - Sun
            - Moon

            ```
            high < low
            ```

            1\. Not a list

            Click

            """.ReplaceLineEndings("\n"), await response.Content.ReadAsStringAsync());

        // Nothing to link to and nothing to read, so no buttons that would only fail.
        panel = await browser.GetAsync("/document/01empty");
        Assert.DoesNotContain("data-share", panel);
        Assert.DoesNotContain("data-download", panel);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.App.GetAsync("/document/01empty?handler=markdown")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.App.GetAsync("/document/none-such?handler=markdown")).StatusCode);
    }

    [Fact]
    public async Task Markdown_that_cant_be_fetched_says_why()
    {
        var browser = await ConnectedAsync();
        var failures = _app.Fakes.Readwise.Failures;

        async Task<(HttpStatusCode, string)> Fetch()
        {
            var response = await browser.App.GetAsync("/document/01doc03?handler=markdown");
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        failures.Enqueue(("/v3/list/", HttpStatusCode.BadGateway, 0));
        Assert.Equal((HttpStatusCode.BadGateway, "Readwise couldn't be reached. Try again in a minute."), await Fetch());
        failures.Enqueue(("/v3/list/", HttpStatusCode.TooManyRequests, 45));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "Readwise's rate limit was reached. Try again in 45 seconds."), await Fetch());

        _app.Library.Items.TryRemove("01doc03", out _);
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch()).Item1);

        failures.Enqueue(("/v3/list/", HttpStatusCode.Unauthorized, 0));
        var (status, message) = await Fetch();
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("Save a new one in Settings", message);
        Assert.Equal(TokenState.Rejected, _app.Users.Find("ada")!.TokenState);

        // Someone else's session can't reach it, and a script without one gets an answer it can read.
        var ben = await _app.SignInAsync("ben");
        Assert.Equal(HttpStatusCode.NotFound, (await ben.App.GetAsync("/document/01doc04?handler=markdown")).StatusCode);
        var signedOut = new HttpRequestMessage(HttpMethod.Get, "/document/01doc04?handler=markdown");
        signedOut.Headers.Add("HX-Request", "true");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client().SendAsync(signedOut)).StatusCode);
    }

    [Fact]
    public async Task Posts_without_the_form_token_are_refused()
    {
        var browser = await ConnectedAsync();
        foreach (var action in new[] { "/settings?handler=Disconnect", "/settings?handler=RotateWebhook", "/signout" })
        {
            var response = await browser.App.PostAsync(action, new FormUrlEncodedContent([]));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Equal(TokenState.Ok, _app.Users.Find("ada")!.TokenState);
    }

    [Fact]
    public async Task Disconnecting_deletes_everything()
    {
        var browser = await ConnectedAsync();
        Assert.Contains("Disconnected", await browser.PostAsync("/settings", "/settings?handler=Disconnect", []));
        Assert.Equal(TokenState.None, _app.Users.Find("ada")!.TokenState);
        Assert.Empty(_app.Store.CountByLocation("ada"));
        Assert.Null(_app.Users.ReadwiseToken("ada"));
        Assert.Equal(31, _app.Library.Items.Count);
    }

    [Fact]
    public async Task Only_admins_can_remove_someone()
    {
        _app.Fakes.Readwise.Libraries["ben-token"] = new FakeLibrary();
        _app.Fakes.Readwise.Libraries["ben-token"].Add(new FakeItem { Id = "01b", Title = "B" });
        await _app.ConnectAsync("ben", "ben-token");
        await ConnectedAsync();

        var ben = await _app.SignInAsync("ben");
        Assert.DoesNotContain("handler=Remove", await ben.GetAsync("/settings"));
        await ben.PostAsync("/settings", "/settings?handler=Remove", Form(("userId", "ada")));
        Assert.StartsWith("/denied", ben.Path);
        Assert.Equal(TokenState.Ok, _app.Users.Find("ada")!.TokenState);

        var ada = await _app.SignInAsync();
        await ada.PostAsync("/settings", "/settings?handler=Remove", Form(("userId", "ben")));
        Assert.Null(_app.Users.Find("ben"));
        Assert.Empty(_app.Store.CountByLocation("ben"));
        Assert.Equal(31, _app.Store.CountByLocation("ada").Sum(l => l.Documents));
    }

    [Fact]
    public async Task A_webhook_brings_the_next_sync_forward()
    {
        var browser = await ConnectedAsync();
        var key = _app.Users.Find("ada")!.WebhookKey!;
        Assert.Contains($"/webhooks/{key}", await browser.GetAsync("/settings"));

        var outside = _app.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await outside.PostAsJsonAsync($"/webhooks/{new string('0', 48)}", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await outside.PostAsJsonAsync($"/webhooks/{key}", new { })).StatusCode);

        await browser.PostAsync("/settings", "/settings?handler=WebhookSecret", Form(("secret", "hush")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.PostAsJsonAsync($"/webhooks/{key}", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.PostAsJsonAsync($"/webhooks/{key}", new { secret = "loud" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await outside.PostAsJsonAsync($"/webhooks/{key}", new { secret = "hush", title = "zibeline" })).StatusCode);
        Assert.DoesNotContain("zibeline", _app.Logs.All);
        Assert.DoesNotContain(key, _app.Logs.All);
        Assert.NotNull(_app.Users.Find("ada")!.LastWebhookAt);

        await browser.PostAsync("/settings", "/settings?handler=RotateWebhook", []);
        Assert.Equal(HttpStatusCode.NotFound, (await outside.PostAsJsonAsync($"/webhooks/{key}", new { secret = "hush" })).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_the_session()
    {
        var browser = await _app.SignInAsync();
        Assert.Contains("signed out", await browser.PostAsync("/settings", "/signout", []));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.App.GetAsync("/settings")).StatusCode);
    }

    /// <summary>A phone fetches these without a session, so a login redirect would quietly break installing.</summary>
    [Fact]
    public async Task A_phone_can_install_it_without_signing_in()
    {
        var phone = _app.Client();
        var denied = await phone.GetStringAsync("/denied");
        Assert.Contains("rel=\"manifest\" href=\"/app.webmanifest\"", denied);
        Assert.Contains("rel=\"apple-touch-icon\" href=\"/icons/apple-touch-icon.png\"", denied);

        var response = await phone.GetAsync("/app.webmanifest");
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType?.MediaType);
        var manifest = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("standalone", manifest["display"]!.GetValue<string>());
        foreach (var icon in manifest["icons"]!.AsArray().Select(i => i!["src"]!.GetValue<string>()).Append("/icons/apple-touch-icon.png"))
        {
            Assert.Equal("image/png", (await phone.GetAsync(icon)).Content.Headers.ContentType?.MediaType);
        }

        // The worker won't install at all if one of the files it keeps is missing.
        var worker = await phone.GetStringAsync("/sw.js");
        var files = JsonNode.Parse(Files().Match(worker).Groups[1].Value)!.AsArray().Select(f => f!.GetValue<string>()).ToList();
        Assert.Contains("/offline.html", files);
        foreach (var file in files) Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync(file)).StatusCode);
    }

    [GeneratedRegex(@"FILES = (\[.*?\]);")]
    private static partial Regex Files();

    [GeneratedRegex("<li class=\"row\"")]
    private static partial Regex Row();
}
