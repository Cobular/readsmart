using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Readsmart.Fakes;

/// <summary>Both fakes on one loopback port, and the settings that point Readsmart at them.</summary>
public sealed class FakeServices : IAsyncDisposable
{
    private readonly WebApplication _app;
    public FakeAuthentik Authentik { get; } = new();
    public FakeReadwise Readwise { get; } = new();

    private FakeServices(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        _app = builder.Build();
        Authentik.Map(_app);
        Readwise.Map(_app);
    }

    public static async Task<FakeServices> StartAsync(int port = 0)
    {
        var fakes = new FakeServices(port);
        await fakes._app.StartAsync();
        fakes.Authentik.Origin = fakes._app.Urls.Single();
        return fakes;
    }

    public Dictionary<string, string> Settings(string publicUrl, string dataDir) => new()
    {
        ["Readsmart:PublicUrl"] = publicUrl,
        ["Readsmart:DataDir"] = dataDir,
        // Made up, and only ever encrypts made-up tokens.
        ["Readsmart:TokenKey"] = Convert.ToBase64String("fake key for tests, 32 bytes ok!"u8),
        ["Readsmart:Auth:Issuer"] = Authentik.Issuer,
        ["Readsmart:Auth:MetadataAddress"] = Authentik.MetadataAddress,
        ["Readsmart:Auth:AllowedGroups:0"] = FakeAuthentik.Users,
        ["Readsmart:Auth:AdminGroup"] = FakeAuthentik.Admins,
        ["Readsmart:Web:Authority"] = Authentik.Origin + "/application/o/readsmart",
        ["Readsmart:Web:ClientId"] = FakeAuthentik.WebClient,
        ["Readsmart:Web:ClientSecret"] = FakeAuthentik.WebSecret,
        ["Readsmart:Discovery:Host"] = "auth.example.test",
        ["Readsmart:Discovery:JwksUri"] = Authentik.Origin + "/application/o/claude/jwks/",
        ["Readsmart:Readwise:BaseUrl"] = Authentik.Origin + "/",
    };

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
