using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Readsmart.Data;

public enum TokenState { None, Ok, Rejected }

public enum BackfillState { None, Documents, Highlights, Done }

public sealed record UserAccount(
    string Id, string? Name, TokenState TokenState, DateTimeOffset? ConnectedAt, string? WebhookKey, bool HasWebhookSecret,
    DateTimeOffset? LastWebhookAt, BackfillState Backfill, string? BackfillPage, DateTimeOffset? BackfillStartedAt,
    int? BackfillTotal, string? ReaderCursor, string? ExportCursor, DateTimeOffset? LastSyncAt,
    DateTimeOffset? LastSweepAt, string? LastError, DateTimeOffset? LastErrorAt);

/// <summary>Accounts, their encrypted Readwise tokens, and where each sync has got to.</summary>
public sealed class UserStore(Database db, TokenVault vault, TimeProvider clock)
{
    private const string Columns = """
        id, name, token_state, connected_at, webhook_key, webhook_secret IS NOT NULL, last_webhook_at, backfill_state,
        backfill_page, backfill_started_at, backfill_total, reader_cursor, export_cursor, last_sync_at, last_sweep_at,
        last_error, last_error_at
        """;

    private string Now => clock.GetUtcNow().ToStored();

    private static UserAccount Map(SqliteDataReader r) => new(
        r.GetString(0), r.Text(1), Enum.Parse<TokenState>(r.GetString(2), true), Timestamps.Parse(r.Text(3)), r.Text(4),
        r.GetBoolean(5), Timestamps.Parse(r.Text(6)), Enum.Parse<BackfillState>(r.GetString(7), true), r.Text(8),
        Timestamps.Parse(r.Text(9)), r.Int(10), r.Text(11), r.Text(12), Timestamps.Parse(r.Text(13)),
        Timestamps.Parse(r.Text(14)), r.Text(15), Timestamps.Parse(r.Text(16)));

    public UserAccount? Find(string userId) => db.Read(c =>
        c.Query($"SELECT {Columns} FROM users WHERE id = $id", Map, ("$id", userId)).FirstOrDefault());

    public List<UserAccount> All() => db.Read(c =>
        c.Query($"SELECT {Columns} FROM users ORDER BY created_at, id", Map));

    public List<UserAccount> Connected() => db.Read(c =>
        c.Query($"SELECT {Columns} FROM users WHERE token_state = 'ok' ORDER BY id", Map));

    /// <summary>Records a sign-in, creating the row the first time.</summary>
    public Task SeenAsync(string userId, string? name, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("""
            INSERT INTO users (id, name, created_at, last_seen_at) VALUES ($id, $name, $now, $now)
            ON CONFLICT (id) DO UPDATE SET last_seen_at = $now, name = COALESCE($name, name)
            """, ("$id", userId), ("$name", name), ("$now", Now)), ct);

    /// <summary>Saves a token Readwise has accepted, and queues a backfill.</summary>
    public Task ConnectAsync(string userId, string token, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("""
            UPDATE users SET token = $token, token_state = 'ok', connected_at = $now,
                webhook_key = COALESCE(webhook_key, $key),
                backfill_state = 'documents', backfill_page = NULL, backfill_started_at = $now, backfill_total = NULL,
                last_error = NULL, last_error_at = NULL
            WHERE id = $id
            """,
            ("$id", userId), ("$token", vault.Encrypt(userId, token)), ("$now", Now), ("$key", NewWebhookKey())), ct);

    public string? ReadwiseToken(string userId) => vault.Decrypt(userId, Secret(userId, "token"));

    public string? WebhookSecret(string userId) => vault.Decrypt(userId, Secret(userId, "webhook_secret"));

    private byte[]? Secret(string userId, string column) => db.Read(c =>
    {
        using var command = c.Command($"SELECT {column} FROM users WHERE id = $id", ("$id", userId));
        return command.ExecuteScalar() as byte[];
    });

    /// <summary>
    /// Forgets the token and everything mirrored with it. The person stays signed in and can
    /// connect again.
    /// </summary>
    public Task DisconnectAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
    {
        c.Run("DELETE FROM annotations WHERE user_id = $id", ("$id", userId));
        c.Run("DELETE FROM documents WHERE user_id = $id", ("$id", userId));
        c.Run("""
            UPDATE users SET token = NULL, token_state = 'none', connected_at = NULL, webhook_key = NULL,
                webhook_secret = NULL, last_webhook_at = NULL, backfill_state = 'none', backfill_page = NULL,
                backfill_started_at = NULL, backfill_total = NULL, reader_cursor = NULL, export_cursor = NULL,
                last_sync_at = NULL, last_sweep_at = NULL, last_error = NULL, last_error_at = NULL
            WHERE id = $id
            """, ("$id", userId));
    }, ct);

    /// <summary>Deletes the account and, by cascade, every row that carries its ID.</summary>
    public Task RemoveAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("DELETE FROM users WHERE id = $id", ("$id", userId)), ct);

    public Task TokenRejectedAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("""
            UPDATE users SET token_state = 'rejected', last_error = 'Readwise no longer accepts this token.', last_error_at = $now
            WHERE id = $id AND token_state = 'ok'
            """, ("$id", userId), ("$now", Now)), ct);

    public Task SyncFailedAsync(string userId, string message, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("UPDATE users SET last_error = $error, last_error_at = $now WHERE id = $id",
            ("$id", userId), ("$error", message), ("$now", Now)), ct);

    public Task BackfillProgressAsync(string userId, BackfillState state, string? page, int? total, CancellationToken ct = default) =>
        db.WriteAsync(c => c.Run("""
            UPDATE users SET backfill_state = $state, backfill_page = $page, backfill_total = COALESCE($total, backfill_total)
            WHERE id = $id
            """, ("$id", userId), ("$state", state.ToString().ToLowerInvariant()), ("$page", page), ("$total", total)), ct);

    /// <summary>A finished sync. Cursors only move here, once every page has been stored.</summary>
    public Task SyncedAsync(string userId, string? readerCursor, string? exportCursor, CancellationToken ct = default) =>
        db.WriteAsync(c => c.Run("""
            UPDATE users SET reader_cursor = COALESCE($reader, reader_cursor), export_cursor = COALESCE($export, export_cursor),
                last_sync_at = $now, last_error = NULL, last_error_at = NULL
            WHERE id = $id
            """, ("$id", userId), ("$reader", readerCursor), ("$export", exportCursor), ("$now", Now)), ct);

    public Task SweptAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("UPDATE users SET last_sweep_at = $now WHERE id = $id", ("$id", userId), ("$now", Now)), ct);

    // Webhooks

    private static string NewWebhookKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public Task RotateWebhookAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("UPDATE users SET webhook_key = $key, webhook_secret = NULL WHERE id = $id AND token IS NOT NULL",
            ("$id", userId), ("$key", NewWebhookKey())), ct);

    public Task SetWebhookSecretAsync(string userId, string? secret, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("UPDATE users SET webhook_secret = $secret WHERE id = $id",
            ("$id", userId), ("$secret", string.IsNullOrWhiteSpace(secret) ? null : vault.Encrypt(userId, secret.Trim()))), ct);

    public string? UserForWebhook(string key) => db.Read(c =>
        c.Scalar<string>("SELECT id FROM users WHERE webhook_key = $key AND token_state = 'ok'", ("$key", key)));

    /// <summary>True when the payload's secret matches, or when the person hasn't saved one.</summary>
    public bool WebhookSecretMatches(string userId, string? presented)
    {
        if (Secret(userId, "webhook_secret") is not { } stored) return true;
        return vault.Decrypt(userId, stored) is { } expected && presented is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(presented));
    }

    public Task WebhookReceivedAsync(string userId, CancellationToken ct = default) => db.WriteAsync(c =>
        c.Run("UPDATE users SET last_webhook_at = $now WHERE id = $id", ("$id", userId), ("$now", Now)), ct);
}
