using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Readsmart.Fakes;

public sealed record FakePerson(string Sub, string Name, params string[] Groups);

/// <summary>
/// Stands in for authentik in tests and on a developer's machine: a login that asks who you
/// are and believes you. It signs with a key made at startup, which nothing real trusts.
/// </summary>
public sealed class FakeAuthentik
{
    public const string ClaudeClient = "https://claude.ai/oauth/mcp-oauth-client-metadata";
    public const string WebClient = "readsmart-web";
    public const string WebSecret = "not-a-secret";
    public const string Users = "readsmart-users";
    public const string Admins = "readsmart-admins";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "fake" };
    private readonly ConcurrentDictionary<string, (FakePerson Person, string Client, string Redirect, string? Nonce, string? Challenge)> _codes = new();
    private readonly ConcurrentDictionary<string, FakePerson> _access = new();

    public List<FakePerson> People { get; } =
    [
        new("ada", "Ada Example", Users, Admins),
        new("ben", "Ben Example", Users),
        new("cam", "Cam Outsider", "some-other-app"),
    ];

    public string Origin { get; set; } = "";
    public string Issuer => Origin + "/";
    public string MetadataAddress => Origin + "/application/o/claude/.well-known/openid-configuration";

    /// <summary>An access token like authentik's. Every part can be made wrong.</summary>
    public string Token(string sub = "ada", string scope = "readsmart offline_access", string[]? groups = null, string audience = ClaudeClient,
        string? issuer = null, TimeSpan? lifetime = null, SigningCredentials? credentials = null, bool withScope = true)
    {
        var claims = new Dictionary<string, object> { ["sub"] = sub, ["groups"] = groups ?? People.FirstOrDefault(p => p.Sub == sub)?.Groups ?? [] };
        if (withScope) claims["scope"] = scope;
        return Sign(claims, audience, issuer ?? Issuer, lifetime ?? TimeSpan.FromMinutes(10), credentials);
    }

    private string Sign(Dictionary<string, object> claims, string audience, string issuer, TimeSpan lifetime, SigningCredentials? credentials = null)
    {
        var expires = DateTime.UtcNow + lifetime;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            Expires = expires,
            IssuedAt = expires.AddHours(-1),
            NotBefore = expires.AddHours(-1),
            SigningCredentials = credentials ?? new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
        });
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/application/o/{app}/.well-known/openid-configuration", () => Results.Json(new
        {
            issuer = Issuer,
            authorization_endpoint = Origin + "/application/o/authorize/",
            token_endpoint = Origin + "/application/o/token/",
            userinfo_endpoint = Origin + "/application/o/userinfo/",
            jwks_uri = Origin + "/application/o/claude/jwks/",
            response_types_supported = new[] { "code" },
            subject_types_supported = new[] { "public" },
            id_token_signing_alg_values_supported = new[] { "RS256" },
        }));

        app.MapGet("/application/o/{app}/jwks/", () =>
        {
            var p = _key.Rsa.ExportParameters(false);
            return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = _key.KeyId, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } } });
        });

        app.MapGet("/application/o/authorize/", (HttpRequest request) =>
        {
            if (People.FirstOrDefault(p => p.Sub == request.Query["login_as"]) is { } person)
            {
                var code = Guid.NewGuid().ToString("N");
                _codes[code] = (person, request.Query["client_id"]!, request.Query["redirect_uri"]!, request.Query["nonce"], request.Query["code_challenge"]);
                return Results.Redirect($"{request.Query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(request.Query["state"]!)}");
            }

            var links = People.Select(p => $"<li><a href=\"{WebUtility.HtmlEncode($"{request.Path}{request.QueryString}&login_as={p.Sub}")}\">{WebUtility.HtmlEncode(p.Name)}</a> ({string.Join(", ", p.Groups)})</li>");
            return Results.Content($"<!doctype html><title>Fake login</title><h1>Fake login</h1><p>Who are you?</p><ul>{string.Concat(links)}</ul>", "text/html");
        });

        app.MapPost("/application/o/token/", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (!_codes.TryRemove(form["code"].ToString(), out var login) || login.Redirect != form["redirect_uri"] || login.Client != form["client_id"]
                || (login.Challenge is { } challenge && Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != challenge)
                || (login.Client == WebClient && form["client_secret"] != WebSecret))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }

            var access = Token(login.Person.Sub, "openid profile", login.Person.Groups, login.Client);
            _access[access] = login.Person;
            var claims = new Dictionary<string, object> { ["sub"] = login.Person.Sub, ["name"] = login.Person.Name, ["groups"] = login.Person.Groups };
            if (login.Nonce is { } nonce) claims["nonce"] = nonce;
            return Results.Json(new { access_token = access, token_type = "Bearer", expires_in = 600, id_token = Sign(claims, login.Client, Issuer, TimeSpan.FromMinutes(10)) });
        });

        app.MapGet("/application/o/userinfo/", (HttpRequest request) =>
            _access.TryGetValue(request.Headers.Authorization.ToString().Replace("Bearer ", ""), out var person)
                ? Results.Json(new { sub = person.Sub, name = person.Name, groups = person.Groups })
                : Results.Unauthorized());
    }
}
