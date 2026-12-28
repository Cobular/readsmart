using Readsmart.Data;
using Readsmart.Embedding;
using Readsmart.Sync;

namespace Readsmart.Search;

/// <summary>How complete and how fresh someone's index is.</summary>
public sealed record IndexState(
    UserAccount User, IReadOnlyList<LocationCount> Locations, EmbeddingProgress Embedding, bool Syncing, TimeSpan? SyncAge)
{
    public int Documents => Locations.Sum(l => l.Documents);

    /// <summary>What's wrong or unfinished, worded for the person or agent reading results. Null when all is well.</summary>
    public string? Warning => this switch
    {
        { User.TokenState: TokenState.Rejected } =>
            "Readwise no longer accepts the saved token, so this index is stale. Save a new token on the settings page.",
        { User.Backfill: not BackfillState.Done } =>
            "The first import is still running, so results are incomplete.",
        { SyncAge: { TotalMinutes: > 30 } } => $"The last sync was {Ago(SyncAge.Value)}, so recent changes may be missing.",
        _ => null,
    };

    public string Freshness => SyncAge is { } age ? $"synced {Ago(age)}" : "not synced yet";

    public static string Ago(TimeSpan age) => age.TotalSeconds < 60 ? "just now"
        : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min ago"
        : age.TotalHours < 48 ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalDays} days ago";

    public static string Duration(TimeSpan time) => time.TotalSeconds < 60 ? "under a minute"
        : time.TotalMinutes < 90 ? $"about {Math.Ceiling(time.TotalMinutes)} min"
        : $"about {Math.Round(time.TotalHours, 1)} h";
}

public sealed class IndexStatus(UserStore users, LibraryStore library, EmbeddingWorker embedding, SyncWorker sync, TimeProvider clock)
{
    public IndexState? For(string userId) => users.Find(userId) is { } user ? For(user) : null;

    public IndexState For(UserAccount user) => new(
        user, library.CountByLocation(user.Id), embedding.Progress(user.Id), sync.IsRunning(user.Id),
        user.LastSyncAt is { } at ? clock.GetUtcNow() - at : null);
}
