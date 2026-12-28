namespace Readsmart;

/// <summary>
/// Everything a deployment sets. Bound from the <c>Readsmart</c> configuration section, so
/// <c>Readsmart__Auth__Issuer</c> in the environment sets <see cref="AuthOptions.Issuer"/>.
/// </summary>
public sealed class ReadsmartOptions
{
    public const string Section = "Readsmart";

    /// <summary>The public origin, with no trailing slash and no <c>/mcp</c>.</summary>
    public string PublicUrl { get; set; } = "";

    /// <summary>Holds the SQLite file and ASP.NET's Data Protection keys.</summary>
    public string DataDir { get; set; } = "data";

    /// <summary>32 random bytes, base64. Encrypts Readwise tokens in the database.</summary>
    public string TokenKey { get; set; } = "";

    public AuthOptions Auth { get; set; } = new();
    public WebLoginOptions Web { get; set; } = new();
    public DiscoveryOptions Discovery { get; set; } = new();
    public ReadwiseOptions Readwise { get; set; } = new();
    public SyncOptions Sync { get; set; } = new();
    public EmbeddingOptions Embedding { get; set; } = new();
    public SearchOptions Search { get; set; } = new();

    public string DatabasePath => Path.Combine(DataDir, "readsmart.db");
    public string SettingsUrl => $"{PublicUrl}/settings";

    /// <summary>Fails at boot, with every problem at once, instead of on the first request.</summary>
    public void Validate()
    {
        var problems = new List<string>();

        if (!Uri.TryCreate(PublicUrl, UriKind.Absolute, out var publicUri))
        {
            problems.Add("PublicUrl must be an absolute URL.");
        }
        else if (publicUri.Scheme != Uri.UriSchemeHttps && !publicUri.IsLoopback)
        {
            problems.Add("PublicUrl must use https.");
        }

        if (!TryDecodeKey(TokenKey, out _))
        {
            problems.Add("TokenKey must be 32 bytes, base64-encoded (openssl rand -base64 32).");
        }

        if (string.IsNullOrWhiteSpace(Auth.Issuer)) problems.Add("Auth:Issuer is required.");
        if (string.IsNullOrWhiteSpace(Auth.MetadataAddress)) problems.Add("Auth:MetadataAddress is required.");
        if (Auth.AllowedGroups.Count == 0) problems.Add("Auth:AllowedGroups needs at least one group.");
        if (Auth.Audiences.Count == 0) problems.Add("Auth:Audiences needs at least one client ID.");
        if (string.IsNullOrWhiteSpace(Auth.Scope)) problems.Add("Auth:Scope is required.");
        if (string.IsNullOrWhiteSpace(Web.Authority)) problems.Add("Web:Authority is required.");
        if (string.IsNullOrWhiteSpace(Web.ClientId)) problems.Add("Web:ClientId is required.");
        if (string.IsNullOrWhiteSpace(Web.ClientSecret)) problems.Add("Web:ClientSecret is required.");

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Readsmart is not configured:\n - " + string.Join("\n - ", problems));
        }
    }

    public static bool TryDecodeKey(string value, out byte[] key)
    {
        key = new byte[32];
        return !string.IsNullOrWhiteSpace(value)
            && Convert.TryFromBase64String(value.Trim(), key, out var written)
            && written == 32;
    }
}

/// <summary>What an access token at <c>/mcp</c> has to satisfy. Authentik issues every one of them.</summary>
public sealed class AuthOptions
{
    public string Issuer { get; set; } = "";

    /// <summary>
    /// The full address of the OpenID configuration document. Authentik serves none at the
    /// global issuer's root, so <c>Authority</c> alone would look in the wrong place.
    /// </summary>
    public string MetadataAddress { get; set; } = "";

    /// <summary>The client IDs Anthropic publishes for Claude and Claude Code.</summary>
    public List<string> Audiences { get; set; } = [];

    public static readonly string[] DefaultAudiences =
    [
        "https://claude.ai/oauth/mcp-oauth-client-metadata",
        "https://claude.ai/oauth/claude-code-client-metadata",
    ];

    public string Scope { get; set; } = "readsmart";

    /// <summary>Membership in any one of these is required on every request.</summary>
    public List<string> AllowedGroups { get; set; } = [];

    /// <summary>Members can see who is connected and delete a person's rows.</summary>
    public string AdminGroup { get; set; } = "";
}

/// <summary>The search page's own login: an ordinary confidential OIDC client.</summary>
public sealed class WebLoginOptions
{
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>
    /// Absolute, not sliding: groups are read at login, so this bounds how long someone
    /// removed from the group can keep using the page. As long as an access token lasts, so
    /// removal takes the same time everywhere. Renewing is a silent trip through authentik.
    /// </summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// The static authorization-server file that points Claude at authentik. Served only for
/// <see cref="Host"/>, through a route in front of authentik's own.
/// </summary>
public sealed class DiscoveryOptions
{
    /// <summary>Authentik's public host. Empty turns the endpoint off.</summary>
    public string Host { get; set; } = "";
    public string JwksUri { get; set; } = "";

    /// <summary>Every scope a server sharing the Claude client entries needs.</summary>
    public List<string> Scopes { get; set; } = [];
}

public sealed class ReadwiseOptions
{
    public string BaseUrl { get; set; } = "https://readwise.io/";
}

public sealed class SyncOptions
{
    public TimeSpan DeltaInterval { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan Overlap { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The hour (UTC) from which the nightly deletion sweep may start.</summary>
    public int SweepHourUtc { get; set; } = 10;
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class SearchOptions
{
    /// <summary>
    /// People whose searches are always logged, by name or ID. Everyone else's are logged only
    /// for the hour after they turn on debug mode.
    /// </summary>
    public List<string> AlwaysLog { get; set; } = [];

    /// <summary>
    /// How much more a document counts when it holds the query's words together and in order.
    /// Zero is off. Measure with <c>eval --exact</c> before changing it.
    /// </summary>
    public double ExactBoost { get; set; }
}

public sealed class EmbeddingOptions
{
    /// <summary>Holds <c>model.onnx</c> and <c>vocab.txt</c>. Without them, search is keyword-only.</summary>
    public string ModelDir { get; set; } = "models/bge-small-en-v1.5";

    /// <summary>Set by <c>EMBED_THREADS</c>. The pod's CPU limit sits above it.</summary>
    public int Threads { get; set; } = 2;

    public int BatchSize { get; set; } = 16;

    /// <summary>How long the worker rests when nothing is waiting.</summary>
    public TimeSpan Idle { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// False embeds only titles, summaries and highlights: the fallback for nodes too slow
    /// to embed full text.
    /// </summary>
    public bool FullText { get; set; } = true;

    /// <summary>Passages less similar than this to the query are not semantic matches.</summary>
    public float MinSimilarity { get; set; } = 0.45f;
}
