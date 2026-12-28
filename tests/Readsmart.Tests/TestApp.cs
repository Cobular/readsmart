using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Readsmart.Data;
using Readsmart.Embedding;
using Readsmart.Fakes;
using Readsmart.Sync;

namespace Readsmart.Tests;

/// <summary>The whole app, exactly as Program.cs builds it, talking to the fakes over real sockets.</summary>
public sealed class TestApp : IAsyncDisposable
{
    public const string Url = "https://localhost";

    private readonly string _data = Directory.CreateTempSubdirectory("readsmart-test-").FullName;
    private readonly WebApplicationFactory<Program> _factory;

    public string Data => _data;
    public FakeServices Fakes { get; }
    public FakeLibrary Library { get; } = new();
    public LogCapture Logs { get; } = new();
    public IServiceProvider Services => _factory.Services;
    public LibraryStore Store => Services.GetRequiredService<LibraryStore>();
    public UserStore Users => Services.GetRequiredService<UserStore>();

    private TestApp(FakeServices fakes, IEmbedder? embedder, Dictionary<string, string>? settings)
    {
        Fakes = fakes;
        fakes.Readwise.Libraries["ada-token"] = Library;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            foreach (var (key, value) in fakes.Settings(Url, _data)) host.UseSetting(key, value);
            host.UseSetting("Readsmart:Sync:Tick", "00:00:00.050");
            // Tests say when to sync.
            host.UseSetting("Readsmart:Sync:DeltaInterval", "1.00:00:00");
            host.UseSetting("Readsmart:Embedding:Idle", "00:00:00.050");
            host.UseSetting("Readsmart:Embedding:ModelDir", Path.Combine(_data, "no-model"));
            foreach (var (key, value) in settings ?? []) host.UseSetting(key, value);
            host.ConfigureLogging(logs => logs.ClearProviders().AddProvider(Logs));
            if (embedder is not null) host.ConfigureTestServices(s => s.AddSingleton(embedder));
        });
    }

    public static async Task<TestApp> StartAsync(bool semantic = false, Dictionary<string, string>? settings = null, IEmbedder? embedder = null) =>
        new(await FakeServices.StartAsync(), embedder ?? (semantic ? new ConceptEmbedder() : null), settings);

    /// <summary>Connects a person the way the settings page does, and waits for their import.</summary>
    public async Task ConnectAsync(string user = "ada", string token = "ada-token")
    {
        await Users.SeenAsync(user, user, default);
        await Users.ConnectAsync(user, token, default);
        Services.GetRequiredService<SyncWorker>().Request(user);
        await UntilAsync(() => Users.Find(user)!.Backfill == BackfillState.Done && !Services.GetRequiredService<SyncWorker>().IsRunning(user));
        if (Services.GetRequiredService<IEmbedder>().Available) await EmbeddedAsync(user);
    }

    public Task EmbeddedAsync(string user = "ada") =>
        UntilAsync(() => Services.GetRequiredService<Readsmart.Search.IndexStatus>().For(Users.Find(user)!).Embedding.Complete);

    public Task DeltaAsync(string user = "ada") =>
        Services.GetRequiredService<SyncEngine>().DeltaAsync(Users.Find(user)!, Users.ReadwiseToken(user)!, default);

    public Task SweepAsync(string user = "ada") =>
        Services.GetRequiredService<SyncEngine>().SweepAsync(Users.Find(user)!, Users.ReadwiseToken(user)!, default);

    public static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 400; i++)
        {
            if (done()) return;
            await Task.Delay(25);
        }

        Assert.Fail("Timed out waiting.");
    }

    // MCP

    public HttpClient Client(bool redirects = false) => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = redirects, BaseAddress = new Uri(Url) });

    public async Task<HttpResponseMessage> McpAsync(string? token, string method = "tools/list", object? parameters = null, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await (client ?? Client()).SendAsync(request);
    }

    public static async Task<JsonNode> ResultAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        var json = body.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal))?[6..] ?? body;
        var message = JsonNode.Parse(json)!;
        Assert.True(message["error"] is null, json);
        return message["result"]!;
    }

    public async Task<ToolAnswer> CallAsync(string tool, object? arguments = null, string user = "ada")
    {
        var result = await ResultAsync(await McpAsync(Fakes.Authentik.Token(user), "tools/call", new { name = tool, arguments = arguments ?? new { } }));
        return new ToolAnswer(result["isError"]?.GetValue<bool>() == true, result["content"]![0]!["text"]!.GetValue<string>(), result["structuredContent"]!);
    }

    // Pages

    /// <summary>Signs in through the whole OIDC redirect dance, like a browser.</summary>
    public async Task<Browser> SignInAsync(string user = "ada")
    {
        var browser = new Browser(Client());
        await browser.GetAsync("/settings", user);
        Assert.Equal((HttpStatusCode.OK, "/settings"), (browser.Status, browser.Path));
        return browser;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await Fakes.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }
}

public sealed record ToolAnswer(bool IsError, string Text, JsonNode Data)
{
    public List<string> Ids => [.. Data["results"]!.AsArray().Select(r => r!["id"]!.GetValue<string>())];
}

public sealed partial class Browser(HttpClient app)
{
    public HttpClient App => app;
    public HttpStatusCode Status { get; private set; }
    public string Path { get; private set; } = "";

    /// <summary>Follows redirects, out to the fake login and back.</summary>
    public async Task<string> GetAsync(string path, string? loginAs = null) => await FollowAsync(await app.GetAsync(path), loginAs);

    public async Task<string> PostAsync(string page, string action, Dictionary<string, string> fields)
    {
        var token = Antiforgery().Match(await GetAsync(page)).Groups[1].Value;
        return await FollowAsync(await app.PostAsync(action, new FormUrlEncodedContent(fields.Append(new("__RequestVerificationToken", token)))));
    }

    private async Task<string> FollowAsync(HttpResponseMessage response, string? loginAs = null)
    {
        using var outside = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        for (var hops = 0; (int)response.StatusCode is >= 300 and < 400 && hops < 10; hops++)
        {
            var next = new Uri(new Uri(TestApp.Url), response.Headers.Location!);
            if (next.Host == "127.0.0.1") response = await outside.GetAsync($"{next}{(loginAs is null ? "" : $"&login_as={loginAs}")}");
            else response = await app.GetAsync(next);
        }

        Status = response.StatusCode;
        Path = response.RequestMessage!.RequestUri!.PathAndQuery;
        return await response.Content.ReadAsStringAsync();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Antiforgery();
}

/// <summary>
/// A tiny stand-in for the model, where words about the same thing point the same way. It
/// makes "meaning" testable without a download.
/// </summary>
public sealed class ConceptEmbedder : IEmbedder
{
    private static readonly string[][] Concepts =
    [
        ["bread", "sourdough", "loaf", "baking", "flour", "yeast"],
        ["ship", "sailing", "harbour", "captain", "voyage", "boat"],
        ["star", "telescope", "galaxy", "astronomy", "nebula"],
        ["garden", "soil", "tomato", "compost", "seedling"],
    ];

    public bool Available => true;
    public string ModelName => "concepts";
    public float[] EmbedQuery(string text) => Embed(text);
    public float[][] EmbedPassages(IReadOnlyList<string> texts) => [.. texts.Select(Embed)];

    private static float[] Embed(string text)
    {
        var vector = new float[OnnxEmbedder.Dimensions];
        for (var i = 0; i < Concepts.Length; i++) vector[i] = Concepts[i].Count(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        return OnnxEmbedder.Normalize(vector);
    }
}

public sealed class LogCapture : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
    public string All => string.Join('\n', _lines);
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) => _lines.Enqueue($"{level} {format(state, e)} {e}");
    public void Dispose() { }
}
