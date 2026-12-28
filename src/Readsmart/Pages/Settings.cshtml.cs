using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Readsmart.Auth;
using Readsmart.Data;
using Readsmart.Readwise;
using Readsmart.Search;
using Readsmart.Sync;
using Readsmart.Web;

namespace Readsmart.Pages;

public sealed class SettingsModel(
    PageUser me, UserStore users, LibraryStore library, IndexStatus status, SyncWorker sync, ReadwiseClient readwise,
    SearchLog searches, ReadsmartOptions options, IAuthorizationService authorization) : PageModel
{
    public UserAccount Account { get; private set; } = null!;
    public IndexState State { get; private set; } = null!;
    public IReadOnlyList<(UserAccount User, int Documents)> People { get; private set; } = [];
    public string Name => me.Name;
    public string MyId => me.Id;
    public string McpUrl => $"{options.PublicUrl}/mcp";
    public string? WebhookUrl => Account.WebhookKey is { } key ? $"{options.PublicUrl}/webhooks/{key}" : null;

    public bool AlwaysLogged => searches.Always(Account);
    public DateTimeOffset? DebugUntil => searches.DebugUntil(me.Id);

    [TempData] public string? Message { get; set; }
    [TempData] public string? TokenError { get; set; }

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnGetStatusAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return Partial("_Status", State);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Account = await me.AccountAsync(ct);
        State = status.For(Account);
        if (me.IsAdmin)
        {
            People = [.. users.All().Select(u => (u, library.CountByLocation(u.Id).Sum(l => l.Documents)))];
        }
    }

    public async Task<IActionResult> OnPostConnectAsync(string? token, CancellationToken ct)
    {
        await me.AccountAsync(ct);
        token = token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length > 200 || token.Any(c => c is <= ' ' or > '~'))
        {
            TokenError = "That doesn't look like a Readwise token. Copy it again from readwise.io/access_token.";
            return RedirectToPage();
        }

        try
        {
            if (!await readwise.ValidateTokenAsync(token, ct))
            {
                TokenError = "Readwise didn't accept that token. Copy it again from readwise.io/access_token.";
                return RedirectToPage();
            }
        }
        catch (Exception e) when (e is ReadwiseException or HttpRequestException or TaskCanceledException)
        {
            TokenError = "Readwise couldn't be reached to check the token, so it wasn't saved. Try again in a minute.";
            return RedirectToPage();
        }

        await sync.WhileStoppedAsync(me.Id, () => users.ConnectAsync(me.Id, token, CancellationToken.None));
        sync.Request(me.Id, clearBackoff: true);
        Message = "Readwise is connected. Your library is importing, and you can search it as it arrives.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        await sync.WhileStoppedAsync(me.Id, () => users.DisconnectAsync(me.Id));
        library.NotifyCleared(me.Id);
        Message = "Disconnected. Your token and everything mirrored with it were deleted from this server. Nothing changed in Readwise.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostWebhookSecretAsync(string? secret)
    {
        await users.SetWebhookSecretAsync(me.Id, secret is { Length: <= 200 } ? secret : null);
        Message = string.IsNullOrWhiteSpace(secret) ? "Webhook secret removed." : "Webhook secret saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRotateWebhookAsync()
    {
        await users.RotateWebhookAsync(me.Id);
        Message = "New webhook address made. The old one has stopped working, so update it in Readwise.";
        return RedirectToPage();
    }

    public IActionResult OnPostDebug(bool on)
    {
        if (on) searches.StartDebug(me.Id);
        else searches.StopDebug(me.Id);
        Message = on ? "Debug mode is on for an hour. Your searches are being logged." : "Debug mode is off. Your searches are no longer logged.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync(string userId)
    {
        if (!(await authorization.AuthorizeAsync(User, Policies.Admin)).Succeeded) return Forbid();
        if (users.Find(userId) is not { } person) return RedirectToPage();

        await sync.WhileStoppedAsync(userId, () => users.RemoveAsync(userId));
        library.NotifyCleared(userId);
        Message = $"Deleted everything stored for {person.Name ?? "that account"}.";
        return RedirectToPage();
    }
}
