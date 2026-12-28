using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using Readsmart.Fakes;

namespace Readsmart.Tests;

public sealed class AuthTests : IAsyncLifetime
{
    private TestApp _app = null!;
    private FakeAuthentik Authentik => _app.Fakes.Authentik;

    public async ValueTask InitializeAsync() => _app = await TestApp.StartAsync();
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<HttpStatusCode> Status(string? token) => (await _app.McpAsync(token)).StatusCode;

    [Fact]
    public async Task A_good_token_is_let_in() => Assert.Equal(HttpStatusCode.OK, await Status(Authentik.Token()));

    [Fact]
    public async Task Claude_codes_client_is_let_in() =>
        Assert.Equal(HttpStatusCode.OK, await Status(Authentik.Token(audience: "https://claude.ai/oauth/claude-code-client-metadata")));

    [Fact]
    public async Task No_token_gets_directions_to_sign_in()
    {
        var response = await _app.McpAsync(null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = response.Headers.WwwAuthenticate.ToString();
        Assert.Contains("scope=\"readsmart offline_access\"", challenge);
        Assert.Contains("resource_metadata=\"https://localhost/.well-known/oauth-protected-resource/mcp\"", challenge);

        var metadata = JsonNode.Parse(await _app.Client().GetStringAsync("/.well-known/oauth-protected-resource/mcp"))!;
        Assert.Equal("https://localhost/mcp", (string?)metadata["resource"]);
        Assert.Equal(Authentik.Issuer, (string?)metadata["authorization_servers"]![0]);
        Assert.Equal(["readsmart", "offline_access"], metadata["scopes_supported"]!.AsArray().Select(s => (string)s!));
    }

    [Fact]
    public async Task Tokens_that_arent_ours_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await Status("nonsense"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(audience: "some-other-client")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(audience: FakeAuthentik.WebClient)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(issuer: "https://elsewhere.example/")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(lifetime: TimeSpan.FromMinutes(-5))));

        var otherKey = new SigningCredentials(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "fake" }, SecurityAlgorithms.RsaSha256);
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(credentials: otherKey)));

        var shared = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64))), SecurityAlgorithms.HmacSha256);
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Authentik.Token(credentials: shared)));
    }

    [Fact]
    public async Task An_unsigned_token_is_refused()
    {
        var parts = Authentik.Token().Split('.');
        var header = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, await Status($"{header}.{parts[1]}."));
    }

    [Fact]
    public async Task A_genuine_token_without_the_scope_or_group_is_forbidden()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token(scope: "offline_access")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token(scope: "readsmart-lite sonos")));
        // An ID token: right issuer, right audience, no scope.
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token(withScope: false)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token(groups: [])));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token("cam")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token(groups: ["Readsmart-Users"])));
    }

    [Fact]
    public async Task Only_a_missing_scope_asks_for_another_sign_in()
    {
        var scope = await _app.McpAsync(Authentik.Token(scope: "offline_access"));
        Assert.Contains("insufficient_scope", scope.Headers.WwwAuthenticate.ToString());
        var group = await _app.McpAsync(Authentik.Token("cam"));
        Assert.DoesNotContain("insufficient_scope", group.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Leaving_the_group_takes_effect_on_the_next_request()
    {
        Assert.Equal(HttpStatusCode.OK, await Status(Authentik.Token("ben")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Authentik.Token("ben", groups: ["something-else"])));
    }

    [Fact]
    public async Task A_page_session_doesnt_open_mcp_and_a_token_doesnt_open_pages()
    {
        var browser = await _app.SignInAsync();
        Assert.Equal(HttpStatusCode.OK, browser.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.McpAsync(null, client: browser.App)).StatusCode);

        var client = _app.Client();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Authentik.Token());
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/settings")).StatusCode);
    }

    [Fact]
    public async Task Someone_outside_the_group_cant_see_a_page()
    {
        var browser = new Browser(_app.Client());
        var page = await browser.GetAsync("/settings", "cam");
        Assert.StartsWith("/denied", browser.Path);
        Assert.Contains("have access", page);
        Assert.Null(_app.Users.Find("cam"));
    }

    [Fact]
    public async Task Pages_send_strangers_to_sign_in()
    {
        foreach (var path in new[] { "/", "/settings", "/document/x" })
        {
            var response = await _app.Client().GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith(Authentik.Origin, response.Headers.Location!.ToString());
        }

        var htmx = new HttpRequestMessage(HttpMethod.Get, "/?q=x");
        htmx.Headers.Add("HX-Request", "true");
        var refresh = await _app.Client().SendAsync(htmx);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        Assert.Equal("true", refresh.Headers.GetValues("HX-Refresh").Single());
    }

    [Fact]
    public async Task Nothing_here_issues_tokens()
    {
        foreach (var path in new[] { "/token", "/oauth/token", "/register", "/authorize", "/.well-known/openid-configuration" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client().GetAsync(path)).StatusCode);
        }
    }

    [Fact]
    public async Task Discovery_answers_only_for_authentiks_host()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _app.Client().GetAsync("/.well-known/oauth-authorization-server")).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Get, "https://auth.example.test/.well-known/oauth-authorization-server");
        var response = await _app.Client().SendAsync(request);
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(Authentik.Issuer, (string?)document["issuer"]);
        Assert.True((bool)document["client_id_metadata_document_supported"]!);
        Assert.Equal("none", (string?)document["token_endpoint_auth_methods_supported"]![0]);
        Assert.Equal("S256", (string?)document["code_challenge_methods_supported"]![0]);
        Assert.StartsWith(Authentik.Origin, (string?)document["token_endpoint"]);
        Assert.Null(document["registration_endpoint"]);
    }

    [Theory]
    [InlineData("GET"), InlineData("DELETE")]
    public async Task Mcp_never_answers_with_a_login_page(string method)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "/mcp");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new("Bearer", Authentik.Token());
        var response = await _app.Client().SendAsync(request);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client().SendAsync(new HttpRequestMessage(new HttpMethod(method), "/mcp"))).StatusCode);
    }

    [Fact]
    public async Task Health_needs_no_sign_in() => Assert.Equal("Healthy", await _app.Client().GetStringAsync("/healthz"));
}
