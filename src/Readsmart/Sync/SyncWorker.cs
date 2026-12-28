using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Readsmart.Data;
using Readsmart.Readwise;

namespace Readsmart.Sync;

/// <summary>
/// Decides who syncs when. People sync side by side, since Readwise's limits are per token,
/// but one person never has two syncs running.
/// </summary>
public sealed class SyncWorker(
    SyncEngine engine, UserStore users, IOptions<ReadsmartOptions> options, TimeProvider clock, ILogger<SyncWorker> logger) : BackgroundService
{
    private sealed record Running(Task Task, CancellationTokenSource Cancel);

    private readonly SyncOptions _options = options.Value.Sync;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<string, bool> _requested = new();
    private readonly ConcurrentDictionary<string, Running> _running = new();
    private readonly ConcurrentDictionary<string, (int Failures, DateTimeOffset RetryAt)> _failures = new();
    private readonly Lock _starting = new();

    /// <summary>Set while a person's rows are being deleted, so no sync writes them back.</summary>
    private readonly HashSet<string> _held = [];

    public bool IsRunning(string userId) => _running.ContainsKey(userId);

    /// <summary>Brings the next delta forward: after connecting, or when a webhook arrives.</summary>
    public void Request(string userId, bool clearBackoff = false)
    {
        if (clearBackoff) _failures.TryRemove(userId, out _);
        _requested[userId] = true;
        _wake.Writer.TryWrite(true);
    }

    /// <summary>Stops a person's sync, runs <paramref name="work"/>, then lets syncs start again.</summary>
    public async Task WhileStoppedAsync(string userId, Func<Task> work)
    {
        Running? running;
        lock (_starting)
        {
            _held.Add(userId);
            _running.TryGetValue(userId, out running);
        }

        try
        {
            if (running is not null)
            {
                await running.Cancel.CancelAsync();
                await running.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await work();
        }
        finally
        {
            lock (_starting) _held.Remove(userId);
            _failures.TryRemove(userId, out _);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                foreach (var user in users.Connected())
                {
                    TryStart(user, stopping);
                }

                using var tick = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                tick.CancelAfter(_options.Tick);
                try
                {
                    await _wake.Reader.ReadAsync(tick.Token);
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogError(e, "The sync loop failed; carrying on");
                await Task.Delay(_options.Tick, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        await Task.WhenAll(_running.Values.Select(r => r.Task)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void TryStart(UserAccount user, CancellationToken stopping)
    {
        lock (_starting)
        {
            if (_held.Contains(user.Id) || _running.ContainsKey(user.Id)) return;
            if (_failures.TryGetValue(user.Id, out var failure) && failure.RetryAt > clock.GetUtcNow()) return;

            // Webhooks arrive in bursts. One delta a few seconds later covers them all.
            var requested = _requested.ContainsKey(user.Id)
                && (user.LastSyncAt is not { } last || clock.GetUtcNow() - last >= TimeSpan.FromSeconds(20));
            var backfill = user.Backfill != BackfillState.Done;
            var delta = requested || user.LastSyncAt is null || clock.GetUtcNow() - user.LastSyncAt >= _options.DeltaInterval;
            var sweep = SweepDue(user);
            if (!backfill && !delta && !sweep) return;

            _requested.TryRemove(user.Id, out _);
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = Task.Run(async () =>
            {
                await gate.Task;
                await RunAsync(user, backfill, sweep, cancel.Token);
            }, CancellationToken.None);
            _running[user.Id] = new Running(task, cancel);
            gate.SetResult();
        }
    }

    private bool SweepDue(UserAccount user)
    {
        var now = clock.GetUtcNow();
        var tonight = new DateTimeOffset(now.UtcDateTime.Date.AddHours(_options.SweepHourUtc), TimeSpan.Zero);
        var latest = now >= tonight ? tonight : tonight.AddDays(-1);
        return user.Backfill == BackfillState.Done && (user.LastSweepAt is null || user.LastSweepAt < latest);
    }

    private async Task RunAsync(UserAccount user, bool backfill, bool sweep, CancellationToken ct)
    {
        try
        {
            if (users.ReadwiseToken(user.Id) is not { } token)
            {
                // The encryption key changed. Saving the token again fixes it.
                await users.TokenRejectedAsync(user.Id, ct);
                return;
            }

            if (backfill)
            {
                await engine.BackfillAsync(user, token, ct);
            }
            else
            {
                // The delta first, so people see fresh results before a long sweep.
                await engine.DeltaAsync(user, token, ct);
                if (sweep) await engine.SweepAsync(user, token, ct);
            }

            _failures.TryRemove(user.Id, out _);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ReadwiseTokenRejectedException)
        {
            await users.TokenRejectedAsync(user.Id, CancellationToken.None);
            logger.LogWarning("Readwise rejected a token; that account's index is now stale");
        }
        catch (Exception e)
        {
            var failures = _failures.TryGetValue(user.Id, out var last) ? last.Failures + 1 : 1;
            var wait = TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, failures - 1)));
            _failures[user.Id] = (failures, clock.GetUtcNow() + wait);
            logger.LogError(e, "A sync failed ({Failures} in a row); retrying in {Minutes:0} min", failures, wait.TotalMinutes);
            await users.SyncFailedAsync(user.Id,
                e is ReadwiseException ? e.Message : "The last sync failed. It will be retried.", CancellationToken.None);
        }
        finally
        {
            _running.TryRemove(user.Id, out _);
            _wake.Writer.TryWrite(true);
        }
    }
}
