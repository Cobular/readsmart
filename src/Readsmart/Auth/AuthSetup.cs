using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

namespace Readsmart.Auth;

public static class Policies
{
    /// <summary>An authentik access token with the scope and a group. A session cookie never satisfies it.</summary>
    public const string Mcp = "mcp";

    /// <summary>A signed-in browser session with a group. A bearer token never satisfies it.</summary>
    public const string Page = "page";

    public const string Admin = "admin";
}

/// <summary>
/// Two ways in, kept apart. Claude brings an access token to <c>/mcp</c>; a person brings a
/// session cookie to the pages. Authentik generates every token, and this app only checks
/// them: it has no token endpoint, no signing key and no other credential it would accept.
/// </summary>
public static class AuthSetup
{
    public const string GroupsClaim = "groups";
    public const string ScopeClaim = "scope";

    public static void AddReadsmartAuth(this IServiceCollection services, ReadsmartOptions options)
    {
        var auth = options.Auth;
        var web = options.Web;

        services.AddAuthentication(schemes =>
            {
                schemes.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                schemes.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                jwt.MetadataAddress = auth.MetadataAddress;
                jwt.RequireHttpsMetadata = !IsLoopback(auth.MetadataAddress);
                // Keep `sub`, `scope` and `groups` under their own names.
                jwt.MapInboundClaims = false;
                jwt.SaveToken = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    ValidateIssuer = true,
                    ValidIssuer = auth.Issuer,
                    ValidateAudience = true,
                    ValidAudiences = auth.Audiences,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    // Public-key signatures only, so no shared secret can ever stand in for a key.
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256],
                    NameClaimType = "sub",
                    RoleClaimType = GroupsClaim,
                };
            })
            .AddMcp(mcp =>
            {
                // JWT decides who someone is; this scheme only tells them where to sign in.
                mcp.ForwardAuthenticate = JwtBearerDefaults.AuthenticationScheme;
                mcp.ResourceMetadata = new ProtectedResourceMetadata
                {
                    Resource = $"{options.PublicUrl}/mcp",
                    ResourceName = Mcp.ServerText.Title,
                    AuthorizationServers = { auth.Issuer },
                    ScopesSupported = [auth.Scope, "offline_access"],
                    BearerMethodsSupported = ["header"],
                };
            })
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, cookie =>
            {
                cookie.Cookie.Name = "readsmart.session";
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.ExpireTimeSpan = web.SessionLifetime;
                cookie.SlidingExpiration = false;
                cookie.AccessDeniedPath = "/denied";
                // The policies below name this scheme, so it's the one asked to sign people in.
                cookie.ForwardChallenge = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, oidc =>
            {
                oidc.Authority = web.Authority;
                oidc.ClientId = web.ClientId;
                oidc.ClientSecret = web.ClientSecret;
                oidc.RequireHttpsMetadata = !IsLoopback(web.Authority);
                oidc.ResponseType = "code";
                // Comes back as a plain redirect, so its cookies never have to be cross-site.
                oidc.ResponseMode = "query";
                oidc.CorrelationCookie.SameSite = SameSiteMode.Lax;
                oidc.NonceCookie.SameSite = SameSiteMode.Lax;
                oidc.UsePkce = true;
                // Read once at login and not kept.
                oidc.SaveTokens = false;
                oidc.CallbackPath = "/signin-oidc";
                oidc.SignedOutCallbackPath = "/signout-callback-oidc";
                oidc.MapInboundClaims = false;
                oidc.GetClaimsFromUserInfoEndpoint = true;
                oidc.ClaimActions.Add(new GroupsClaimAction());
                oidc.Scope.Clear();
                oidc.Scope.Add("openid");
                oidc.Scope.Add("profile");
                oidc.TokenValidationParameters.NameClaimType = "name";
                oidc.TokenValidationParameters.RoleClaimType = GroupsClaim;

                oidc.Events.OnRedirectToIdentityProvider = context =>
                {
                    // A session that ran out mid-page. A script can't follow a redirect to
                    // authentik, and a posted form mustn't, so start from a fresh page.
                    if (context.Request.Headers.ContainsKey("HX-Request"))
                    {
                        context.Response.Headers["HX-Refresh"] = "true";
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.HandleResponse();
                    }
                    else if (!HttpMethods.IsGet(context.Request.Method))
                    {
                        context.Response.StatusCode = StatusCodes.Status303SeeOther;
                        context.Response.Headers.Location = (context.Request.PathBase + context.Request.Path).Value;
                        context.HandleResponse();
                    }

                    return Task.CompletedTask;
                };
                oidc.Events.OnTicketReceived = context =>
                {
                    context.Principal = Slim(context.Principal!, auth);
                    return Task.CompletedTask;
                };
                oidc.Events.OnRemoteFailure = context =>
                {
                    // A stale tab or a second click on the login page, usually. Start again cleanly.
                    context.HandleResponse();
                    context.Response.Redirect("/denied?reason=signin");
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Mcp, policy => policy
                .AddAuthenticationSchemes(McpAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => HasScope(context.User, auth.Scope) && InAllowedGroup(context.User, auth) && UserId(context.User) is not null))
            .AddPolicy(Policies.Page, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => InAllowedGroup(context.User, auth) && UserId(context.User) is not null))
            .AddPolicy(Policies.Admin, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => InAllowedGroup(context.User, auth) && IsAdmin(context.User, auth)))
            // Anything that doesn't say otherwise needs a signed-in, allowed person.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => InAllowedGroup(context.User, auth))
                .Build());
    }

    public static string? UserId(ClaimsPrincipal user) => user.FindFirst("sub")?.Value is { Length: > 0 } sub ? sub : null;

    /// <summary>
    /// Authentik keeps refreshing tokens for someone taken out of the group, so this check is
    /// what refuses them.
    /// </summary>
    public static bool InAllowedGroup(ClaimsPrincipal user, AuthOptions auth) =>
        user.FindAll(GroupsClaim).Any(c => auth.AllowedGroups.Contains(c.Value, StringComparer.Ordinal));

    public static bool IsAdmin(ClaimsPrincipal user, AuthOptions auth) =>
        auth.AdminGroup.Length > 0 && user.HasClaim(GroupsClaim, auth.AdminGroup);

    /// <summary>
    /// The Claude client entries are shared between MCP servers, so a token can be genuine and
    /// still be meant for another one. It also keeps out ID tokens, which carry no scope.
    /// </summary>
    public static bool HasScope(ClaimsPrincipal user, string scope) =>
        user.FindAll(ScopeClaim).SelectMany(c => c.Value.Split(' ')).Contains(scope, StringComparer.Ordinal);

    /// <summary>Just what the pages use, so the cookie stays small and carries no other group names.</summary>
    private static ClaimsPrincipal Slim(ClaimsPrincipal user, AuthOptions auth)
    {
        var claims = new List<Claim>();
        if (UserId(user) is { } id) claims.Add(new Claim("sub", id));
        var name = user.FindFirst("name")?.Value is { Length: > 0 } full ? full : user.FindFirst("preferred_username")?.Value;
        if (name is not null) claims.Add(new Claim("name", name));
        claims.AddRange(user.FindAll(GroupsClaim).Select(c => c.Value).Distinct()
            .Where(g => auth.AllowedGroups.Contains(g) || g == auth.AdminGroup).Select(g => new Claim(GroupsClaim, g)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, OpenIdConnectDefaults.AuthenticationScheme, "name", GroupsClaim));
    }

    private static bool IsLoopback(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    /// <summary>
    /// Takes groups from the userinfo response when the ID token had none. The handler drops
    /// any userinfo claim that no action names.
    /// </summary>
    private sealed class GroupsClaimAction() : Microsoft.AspNetCore.Authentication.OAuth.Claims.ClaimAction(GroupsClaim, ClaimValueTypes.String)
    {
        public override void Run(System.Text.Json.JsonElement userData, ClaimsIdentity identity, string issuer)
        {
            if (identity.HasClaim(c => c.Type == GroupsClaim) || !userData.TryGetProperty(GroupsClaim, out var groups)) return;
            var values = groups.ValueKind == System.Text.Json.JsonValueKind.Array ? groups.EnumerateArray().ToArray() : [groups];
            foreach (var value in values)
            {
                if (value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    identity.AddClaim(new Claim(GroupsClaim, value.GetString()!, ClaimValueTypes.String, issuer));
                }
            }
        }
    }
}
