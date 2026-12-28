using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using Readsmart.Data;

namespace Readsmart.Embedding;

public sealed record EmbeddingProgress(bool Enabled, int Done, int Total, double? PassagesPerSecond, TimeSpan? Remaining)
{
    public bool Complete => Done >= Total;

    /// <summary>Rounded down, so 100 always means finished.</summary>
    public int Percent => Total == 0 ? 100 : (int)Math.Floor(100.0 * Done / Total);
}

/// <summary>
/// Embeds new passages in the background: one worker, a fixed number of threads, and turns
/// between people so one backfill doesn't hold up everyone else.
/// </summary>
public sealed class EmbeddingWorker(
    IEmbedder embedder, LibraryStore library, VectorIndex index, IOptions<ReadsmartOptions> options, ILogger<EmbeddingWorker> logger) : BackgroundService
{
    private const int Fetch = 128;
    private readonly EmbeddingOptions _options = options.Value.Embedding;
    private readonly ConcurrentDictionary<string, bool> _busy = new();

    /// <summary>Passages per second across everyone, smoothed over the last several batches.</summary>
    private double _rate;

    public EmbeddingProgress Progress(string userId)
    {
        var counts = library.CountPassages(userId, _options.FullText);
        if (!embedder.Available) return new EmbeddingProgress(false, counts.Embedded, counts.Total, null, null);

        var rate = Volatile.Read(ref _rate);
        var left = counts.Total - counts.Embedded;
        // The worker takes turns, so everyone waiting shares the rate.
        double? mine = rate > 0 ? rate / Math.Max(1, _busy.Count) : null;
        return new EmbeddingProgress(true, counts.Embedded, counts.Total, mine,
            left == 0 || mine is null ? null : TimeSpan.FromSeconds(left / mine.Value));
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!embedder.Available) return;
        await library.UseEmbeddingModelAsync(embedder.ModelName, stopping);

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var waiting = library.UsersWithPendingPassages(_options.FullText);
                foreach (var gone in _busy.Keys.Except(waiting)) _busy.TryRemove(gone, out _);
                foreach (var userId in waiting) _busy[userId] = true;

                foreach (var userId in waiting)
                {
                    await EmbedSomeAsync(userId, stopping);
                }

                if (waiting.Count == 0) await Task.Delay(_options.Idle, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Embedding failed; retrying in a minute");
                await Task.Delay(TimeSpan.FromMinutes(1), stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task EmbedSomeAsync(string userId, CancellationToken ct)
    {
        // Similar lengths together: a batch is padded to its longest passage.
        var batches = library.PendingPassages(userId, Fetch, _options.FullText)
            .Select(p => (Passage: p, Text: TextFor(p)))
            .OrderBy(p => p.Text.Length)
            .Chunk(Math.Max(1, _options.BatchSize));

        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var clock = Stopwatch.StartNew();
            // Off the thread pool's shared threads: a batch is a second or so of solid CPU.
            var vectors = await Task.Factory.StartNew(() => embedder.EmbedPassages([.. batch.Select(b => b.Text)]),
                ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var stored = await library.SaveVectorsAsync(userId,
                [.. batch.Select((b, i) => (b.Passage.Pid, OnnxEmbedder.ToBytes(vectors[i])))], ct);
            index.Add(userId, batch.Select((b, i) => (b.Passage.Pid, b.Passage.Rid, b.Passage.Kind, vectors[i])).Where(v => stored.Contains(v.Pid)));

            var rate = batch.Length / Math.Max(0.001, clock.Elapsed.TotalSeconds);
            Volatile.Write(ref _rate, _rate == 0 ? rate : _rate * 0.9 + rate * 0.1);
        }
    }

    /// <summary>A passage carries its document's title: "he refused" means little without it.</summary>
    private static string TextFor(PendingPassage passage) =>
        passage.Kind == "meta" || passage.Title.Length == 0 ? passage.Text : $"{passage.Title}\n\n{passage.Text}";
}
