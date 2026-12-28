using Microsoft.Net.Http.Headers;

namespace Readsmart.Auth;

/// <summary>
/// Adds the scopes to ask for to a refusal from <c>/mcp</c>. The MCP SDK's own challenge names
/// only the metadata file, and a client that doesn't ask for <c>offline_access</c> gets no
/// refresh token, so its user would sign in again every few minutes.
/// </summary>
public sealed class ScopeChallenge(RequestDelegate next, ReadsmartOptions options)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/mcp")) context.Response.OnStarting(AddScope, context);
        return next(context);
    }

    private Task AddScope(object state)
    {
        var context = (HttpContext)state;
        var scope = $"scope=\"{options.Auth.Scope} offline_access\"";
        var metadata = $"resource_metadata=\"{options.PublicUrl}/.well-known/oauth-protected-resource/mcp\"";
        var headers = context.Response.Headers;
        if (context.Response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            headers[HeaderNames.WWWAuthenticate] = $"Bearer {metadata}, {scope}";
        }
        else if (context.Response.StatusCode == StatusCodes.Status403Forbidden && !AuthSetup.HasScope(context.User, options.Auth.Scope))
        {
            // Signing in again can fix this one. It can't fix being outside the group.
            headers[HeaderNames.WWWAuthenticate] = $"Bearer error=\"insufficient_scope\", {metadata}, {scope}";
        }

        return Task.CompletedTask;
    }
}
