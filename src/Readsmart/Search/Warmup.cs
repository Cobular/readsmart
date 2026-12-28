using System.Diagnostics;
using Readsmart.Data;
using Readsmart.Embedding;

namespace Readsmart.Search;

/// <summary>
/// Loads the index before the server takes requests, after <see cref="Database.ReadAhead"/>
/// has the file in the system's cache. Left to the first search, that search and everything
/// behind it waits.
/// </summary>
public sealed class Warmup(
    UserStore users, LibraryStore library, IEmbedder embedder, VectorIndex vectors, SearchService search,
    ILogger<Warmup> logger)
{
    public async Task RunAsync()
    {
        var clock = Stopwatch.StartNew();
        try
        {
            var people = users.All().Where(u => u.TokenState != TokenState.None).ToList();
            // Before any load: vectors from an older model must be gone, not in memory beside the new ones.
            if (embedder.Available) await library.UseEmbeddingModelAsync(embedder.ModelName);
            foreach (var user in people)
            {
                vectors.Load(user.Id);
                // Once through the whole path, model included.
                search.Search(user.Id, new SearchRequest { Query = "warm up" });
            }

            logger.LogInformation("Index loaded in {Seconds:0.0} s for {People} connected", clock.Elapsed.TotalSeconds, people.Count);
        }
        catch (Exception e)
        {
            // Only speed is lost. The first search does the loading, as it would have.
            logger.LogWarning(e, "The index didn't load ahead of time");
        }
    }
}
