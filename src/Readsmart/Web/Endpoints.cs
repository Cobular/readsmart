using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Readsmart.Auth;
using Readsmart.Data;
using Readsmart.Sync;

namespace Readsmart.Web;

public static class Endpoints
{
    /// <summary>
    /// The authorization-server file for authentik's host. Authentik accepts Claude's published
    /// client ID but doesn't advertise that it does, so this says it. It is a signpost only:
    /// every address in it is authentik's.
    /// </summary>
    public static void MapDiscovery(this WebApplication app, ReadsmartOptions options)
    {
        var discovery = options.Discovery;
        if (discovery.Host.Length == 0) return;

        var issuer = options.Auth.Issuer;
        var root = issuer.TrimEnd('/');
        var document = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = $"{root}/application/o/authorize/",
            ["token_endpoint"] = $"{root}/application/o/token/",
            ["revocation_endpoint"] = $"{root}/application/o/revoke/",
            ["jwks_uri"] = discovery.JwksUri,
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            // Claude uses its published client ID only when it sees both of these.
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["client_id_metadata_document_supported"] = true,
            ["scopes_supported"] = discovery.Scopes.Count > 0 ? discovery.Scopes : [options.Auth.Scope, "offline_access"],
        });

        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "public, max-age=300";
                context.Response.Headers.AccessControlAllowOrigin = "*";
                return Results.Text(document, "application/json");
            })
            .RequireHost(discovery.Host)
            .AllowAnonymous();
    }

    /// <summary>
    /// Readwise calls this when something changes. It only brings the next delta forward: the
    /// body is read for its secret and then dropped.
    /// </summary>
    public static void MapWebhooks(this WebApplication app) =>
        app.MapPost("/webhooks/{key:length(48)}", async (string key, HttpContext context, UserStore users, SyncWorker sync) =>
        {
            if (users.UserForWebhook(key) is not { } userId) return Results.NotFound();

            string? secret = null;
            try
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("secret", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    secret = value.GetString();
                }
            }
            catch (JsonException)
            {
                // Readwise's "Test Endpoint" doesn't say what it sends. It still wants a success.
            }

            if (!users.WebhookSecretMatches(userId, secret)) return Results.Unauthorized();

            await users.WebhookReceivedAsync(userId, context.RequestAborted);
            sync.Request(userId);
            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

    public static void MapSignOut(this WebApplication app) =>
        app.MapPost("/signout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            // This app's session only. Signing out of authentik is authentik's business.
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/denied?reason=signedout");
        }).AllowAnonymous();
}

public sealed class SecurityHeaders(RequestDelegate next)
{
    // Images come from wherever an article's did. Everything else is this app's own.
    private const string Policy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' https: data:; connect-src 'self'; "
        + "font-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'; manifest-src 'self'";

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = Policy;
        headers.XContentTypeOptions = "nosniff";
        // Thumbnails load from publishers; they don't need to know from where.
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        return next(context);
    }
}

/// <summary>The signed-in person's account, created the first time they visit.</summary>
public sealed class PageUser(IHttpContextAccessor http, UserStore users, ReadsmartOptions options)
{
    private System.Security.Claims.ClaimsPrincipal Principal => http.HttpContext!.User;

    public string Id => AuthSetup.UserId(Principal) ?? throw new InvalidOperationException("No signed-in user.");
    public string Name => Principal.FindFirst("name")?.Value ?? "Signed in";
    public bool IsAdmin => AuthSetup.IsAdmin(Principal, options.Auth);

    public async Task<UserAccount> AccountAsync(CancellationToken ct)
    {
        if (users.Find(Id) is { } known && known.Name == Principal.FindFirst("name")?.Value) return known;
        await users.SeenAsync(Id, Principal.FindFirst("name")?.Value, ct);
        return users.Find(Id)!;
    }
}
