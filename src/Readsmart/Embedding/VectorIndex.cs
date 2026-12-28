using System.Collections.Concurrent;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Readsmart.Data;

namespace Readsmart.Embedding;

public readonly record struct VectorHit(long Pid, int Rid, float Similarity);

[Flags]
public enum PassageKinds { None = 0, Meta = 1, Passage = 2, Highlight = 4, Note = 8, All = Meta | Passage | Highlight | Note }

/// <summary>
/// Each person's embeddings, held in memory and compared one by one. SQLite keeps the
/// durable copy; a person's set loads on their first search.
/// </summary>
public sealed class VectorIndex : IPassageObserver
{
    private const int Size = OnnxEmbedder.Dimensions;
    private readonly LibraryStore _library;
    private readonly ConcurrentDictionary<string, UserVectors> _users = new();

    public VectorIndex(LibraryStore library)
    {
        _library = library;
        library.Observe(this);
    }

    public static PassageKinds Kind(string kind) => kind switch
    {
        "meta" => PassageKinds.Meta,
        "passage" => PassageKinds.Passage,
        "highlight" => PassageKinds.Highlight,
        "note" => PassageKinds.Note,
        _ => PassageKinds.None,
    };

    /// <summary>The nearest passages, best first.</summary>
    /// <param name="documents">Null searches every document; otherwise only these.</param>
    public List<VectorHit> Search(string userId, ReadOnlySpan<float> query, int limit, float minSimilarity,
        PassageKinds kinds = PassageKinds.All, HashSet<int>? documents = null)
    {
        var set = Loaded(userId);
        var best = new PriorityQueue<VectorHit, (float, long)>(limit + 1);

        set.Gate.EnterReadLock();
        try
        {
            var data = CollectionsMarshal.AsSpan(set.Data);
            for (var i = 0; i < set.Pids.Count; i++)
            {
                if ((set.Kinds[i] & kinds) == 0 || (documents is not null && !documents.Contains(set.Rids[i]))) continue;

                var similarity = TensorPrimitives.Dot(data.Slice(i * Size, Size), query);
                if (similarity < minSimilarity) continue;

                // Ties break on the ID, so the same index always gives the same order.
                best.Enqueue(new VectorHit(set.Pids[i], set.Rids[i], similarity), (similarity, -set.Pids[i]));
                if (best.Count > limit) best.Dequeue();
            }
        }
        finally
        {
            set.Gate.ExitReadLock();
        }

        var hits = new List<VectorHit>(best.Count);
        while (best.TryDequeue(out var hit, out _)) hits.Add(hit);
        hits.Reverse();
        return hits;
    }

    /// <summary>One vector standing for a whole document: the average of its passages.</summary>
    public float[]? Centroid(string userId, int rid)
    {
        var set = Loaded(userId);
        var sum = new float[Size];
        var found = false;

        set.Gate.EnterReadLock();
        try
        {
            var data = CollectionsMarshal.AsSpan(set.Data);
            for (var i = 0; i < set.Pids.Count; i++)
            {
                if (set.Rids[i] != rid) continue;
                TensorPrimitives.Add(sum, data.Slice(i * Size, Size), sum);
                found = true;
            }
        }
        finally
        {
            set.Gate.ExitReadLock();
        }

        return found ? OnnxEmbedder.Normalize(sum) : null;
    }

    /// <summary>Call after the vectors are committed.</summary>
    public void Add(string userId, IEnumerable<(long Pid, int Rid, string Kind, float[] Vector)> vectors)
    {
        // Someone who hasn't searched yet has nothing loaded; the table has it all for later.
        if (!_users.TryGetValue(userId, out var set)) return;
        set.Gate.EnterWriteLock();
        try
        {
            foreach (var (pid, rid, kind, vector) in vectors) set.Put(pid, rid, Kind(kind), vector);
        }
        finally
        {
            set.Gate.ExitWriteLock();
        }
    }

    public void Removed(string userId, IReadOnlyCollection<long> pids)
    {
        if (!_users.TryGetValue(userId, out var set)) return;
        set.Gate.EnterWriteLock();
        try
        {
            foreach (var pid in pids) set.Remove(pid);
        }
        finally
        {
            set.Gate.ExitWriteLock();
        }
    }

    public void Cleared(string userId) => _users.TryRemove(userId, out _);

    /// <summary>Reads someone's vectors in now, so their first search doesn't have to.</summary>
    public void Load(string userId) => Loaded(userId);

    private UserVectors Loaded(string userId)
    {
        var set = _users.GetOrAdd(userId, _ => new UserVectors());
        if (set.IsLoaded) return set;

        // Held through the read, so an Add or Removed that commits meanwhile applies after it.
        set.Gate.EnterWriteLock();
        try
        {
            if (!set.IsLoaded)
            {
                _library.ReadVectors(userId, (pid, rid, kind, bytes) =>
                {
                    if (bytes.Length == Size * sizeof(float)) set.Put(pid, rid, Kind(kind), MemoryMarshal.Cast<byte, float>(bytes));
                });
                set.IsLoaded = true;
            }
        }
        finally
        {
            set.Gate.ExitWriteLock();
        }

        return set;
    }

    private sealed class UserVectors
    {
        private readonly Dictionary<long, int> _slots = [];

        public ReaderWriterLockSlim Gate { get; } = new();
        public volatile bool IsLoaded;
        public List<long> Pids { get; } = [];
        public List<int> Rids { get; } = [];
        public List<PassageKinds> Kinds { get; } = [];
        public List<float> Data { get; } = [];

        public void Put(long pid, int rid, PassageKinds kind, ReadOnlySpan<float> vector)
        {
            if (!_slots.TryAdd(pid, Pids.Count)) return;
            Pids.Add(pid);
            Rids.Add(rid);
            Kinds.Add(kind);
            Data.AddRange(vector);
        }

        /// <summary>Moves the last vector into the gap, so the array stays packed.</summary>
        public void Remove(long pid)
        {
            if (!_slots.Remove(pid, out var slot)) return;
            var last = Pids.Count - 1;
            if (slot != last)
            {
                Pids[slot] = Pids[last];
                Rids[slot] = Rids[last];
                Kinds[slot] = Kinds[last];
                var data = CollectionsMarshal.AsSpan(Data);
                data.Slice(last * Size, Size).CopyTo(data.Slice(slot * Size, Size));
                _slots[Pids[slot]] = slot;
            }

            Pids.RemoveAt(last);
            Rids.RemoveAt(last);
            Kinds.RemoveAt(last);
            Data.RemoveRange(last * Size, Size);
        }
    }
}
