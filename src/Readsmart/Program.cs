using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using Readsmart;
using Readsmart.Auth;
using Readsmart.Data;
using Readsmart.Embedding;
using Readsmart.Mcp;
using Readsmart.Readwise;
using Readsmart.Search;
using Readsmart.Sync;
using Readsmart.Web;

// As a container's first process, a crashing .NET app can't abort itself: Linux ignores the
// signal and it spins on a full core instead. Exit, so the pod restarts and says why.
AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
{
    Console.Error.WriteLine(crash.ExceptionObject);
    Environment.Exit(1);
};

var builder = WebApplication.CreateBuilder(args);

var options = new ReadsmartOptions();
builder.Configuration.GetSection(ReadsmartOptions.Section).Bind(options);
options.PublicUrl = options.PublicUrl.TrimEnd('/');
if (options.Auth.Audiences.Count == 0) options.Auth.Audiences.AddRange(AuthOptions.DefaultAudiences);
if (int.TryParse(builder.Configuration["EMBED_THREADS"], out var threads)) options.Embedding.Threads = threads;
options.Validate();
ReadsmartOptions.TryDecodeKey(options.TokenKey, out var tokenKey);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
});

var services = builder.Services;
services.AddSingleton(options);
services.AddSingleton<IOptions<ReadsmartOptions>>(Options.Create(options));
services.AddSingleton(TimeProvider.System);
services.AddSingleton(new TokenVault(tokenKey));
services.AddSingleton(_ => new Database(options.DatabasePath));
services.AddSingleton<UserStore>();
services.AddSingleton<LibraryStore>();
services.AddSingleton<IEmbedder, OnnxEmbedder>();
services.AddSingleton<VectorIndex>();
services.AddSingleton<SearchService>();
services.AddSingleton<IndexStatus>();
services.AddSingleton<Evaluation>();
services.AddSingleton<SearchLog>();
services.AddSingleton<Warmup>();
services.AddSingleton<SyncEngine>();
services.AddSingleton<SyncWorker>();
services.AddSingleton<EmbeddingWorker>();
services.AddHostedService(p => p.GetRequiredService<SyncWorker>());
services.AddHostedService(p => p.GetRequiredService<EmbeddingWorker>());
services.AddSingleton<ReadwiseLimits>();
services.AddHttpClient<ReadwiseClient>(http =>
{
    http.BaseAddress = new Uri(options.Readwise.BaseUrl);
    http.Timeout = TimeSpan.FromSeconds(120);
    http.DefaultRequestHeaders.UserAgent.ParseAdd("readsmart/1.0");
});

// Readsmart's sign-in survives a restart, so an image bump doesn't sign everyone out.
services.AddDataProtection()
    .SetApplicationName("readsmart")
    .PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(options.DataDir, "keys")));

services.AddReadsmartAuth(options);
services.AddHttpContextAccessor();
services.AddScoped<Caller>();
services.AddScoped<PageUser>();
services.AddRazorPages(razor =>
{
    razor.Conventions.AuthorizeFolder("/", Policies.Page);
    razor.Conventions.AllowAnonymousToPage("/Denied");
});
services.AddRouting(routing => routing.LowercaseUrls = true);
services.AddHealthChecks();

services.AddMcpServer(mcp =>
    {
        mcp.ServerInfo = new Implementation
        {
            Name = ServerText.Name,
            Title = ServerText.Title,
            Version = builder.Configuration["APP_VERSION"] ?? "dev",
        };
        mcp.ServerInstructions = ServerText.Instructions;
    })
    // Every call stands alone: nothing to lose on a restart, and each one is checked afresh.
    .WithHttpTransport(http => http.Stateless = true)
    .WithRequestFilters(filters => filters.AddCallToolFilter(ArgumentCheck.Wrap))
    .WithTools<ReadTools>(ToolJson.Options)
    .WithTools<WriteTools>(ToolJson.Options);

// Only Traefik can reach the pod (the NetworkPolicy sees to that), so its headers are trusted.
services.Configure<ForwardedHeadersOptions>(forwarded =>
{
    forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
});

var app = builder.Build();

// Before anything opens the database. `eval` runs beside a server that has done this.
if (args is not ["eval", ..])
{
    var reading = System.Diagnostics.Stopwatch.StartNew();
    var bytes = Database.ReadAhead(options.DatabasePath);
    app.Logger.LogInformation("Read {Megabytes:0} MB of index in {Seconds:0.0} s", bytes / 1e6, reading.Elapsed.TotalSeconds);
}

// Open the database now: a bad volume or a newer schema should stop the rollout.
app.Services.GetRequiredService<Database>();
app.Services.GetRequiredService<VectorIndex>();

// `eval < questions.json`, beside the running server: it only reads.
if (args is ["eval", ..])
{
    if (Evaluation.Settings.Parse(args[1..]) is not { } settings)
    {
        Console.Error.WriteLine("Usage: eval [--user NAME] [--exact BOOST] [--sample COUNT] < questions.json");
        return 2;
    }

    return app.Services.GetRequiredService<Evaluation>().Run(Console.In, Console.Out, settings);
}

await app.Services.GetRequiredService<Warmup>().RunAsync();

app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeaders>();
app.UseExceptionHandler("/denied?reason=error");
app.UseStaticFiles();
app.UseRouting();
app.UseMiddleware<ScopeChallenge>();
app.UseAuthentication();
// Clients probe well-known paths. "Not here" is the answer, rather than a login page.
app.Use((context, next) =>
{
    if (context.GetEndpoint() is not null) return next(context);
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    return Task.CompletedTask;
});
app.UseAuthorization();

app.MapHealthChecks("/healthz").AllowAnonymous();
app.MapDiscovery(options);
app.MapWebhooks();
app.MapSignOut();
app.MapMcp("/mcp").RequireAuthorization(Policies.Mcp);
// Clients try GET for a stream, which a stateless server doesn't have. Still 401 without a token.
app.MapMethods("/mcp", ["GET", "DELETE"], (HttpContext context) =>
{
    context.Response.Headers.Allow = "POST";
    return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
}).RequireAuthorization(Policies.Mcp);
app.MapRazorPages();

app.Run();
return 0;

/// <summary>Named so tests can start the whole app.</summary>
public partial class Program;
