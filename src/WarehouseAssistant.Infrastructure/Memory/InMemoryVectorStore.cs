using WarehouseAssistant.Application;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Infrastructure.Memory;

/// <summary>
/// A non-persistent, brute-force vector store: exact cosine similarity over everything it holds.
///
/// Intended for evaluation runs and tests, where it removes the need for a running Qdrant. It returns the same kind of
/// score as Qdrant's cosine distance (similarity, higher is better), so thresholds carry over in principle.
/// Differences from Qdrant, stated plainly: search is exact rather than approximate (HNSW), which should not matter at
/// ~100 vectors but is not proven here; it is O(n) per query, so it does not scale; nothing survives a restart.
/// Not for serving traffic.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private sealed record Entry(IndexedChunk Item, float[] Vector, double Norm);

    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly object _gate = new();

    public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyDictionary<Guid, string>> GetEmbedKeysAsync(string documentPath, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyDictionary<Guid, string> keys = _entries.Values
                .Where(e => e.Item.Chunk.DocumentPath == documentPath)
                .ToDictionary(e => e.Item.Chunk.Id, e => e.Item.EmbedKey);
            return Task.FromResult(keys);
        }
    }

    public Task<IReadOnlyCollection<string>> ListDocumentPathsAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyCollection<string> paths = _entries.Values.Select(e => e.Item.Chunk.DocumentPath).Distinct(StringComparer.Ordinal).ToList();
            return Task.FromResult(paths);
        }
    }

    public Task UpsertAsync(IReadOnlyList<IndexedChunk> chunks, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var item in chunks)
            {
                var vector = item.Vector.ToArray();   // copy: the caller's buffer may be reused
                _entries[item.Chunk.Id] = new Entry(item, vector, Norm(vector));
            }
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var id in ids) _entries.Remove(id);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(ReadOnlyMemory<float> vector, int k, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        var query = vector.ToArray();
        var queryNorm = Norm(query);

        Entry[] snapshot;
        lock (_gate) snapshot = _entries.Values.ToArray();

        IReadOnlyList<RetrievedChunk> hits = snapshot
            .Select(e => new RetrievedChunk(e.Item.Chunk, Cosine(query, queryNorm, e)))
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Chunk.DocumentPath, StringComparer.Ordinal)   // deterministic order on exact ties
            .ThenBy(h => h.Chunk.Index)
            .Take(k)
            .ToList();
        return Task.FromResult(hits);
    }

    private static float Cosine(float[] query, double queryNorm, Entry entry)
    {
        if (entry.Vector.Length != query.Length)
            throw new InvalidOperationException(
                $"Query has {query.Length} dimensions but stored vectors have {entry.Vector.Length}: the embedding model changed without re-ingesting.");
        if (queryNorm == 0 || entry.Norm == 0) return 0f;

        double dot = 0;
        for (var i = 0; i < query.Length; i++) dot += query[i] * (double)entry.Vector[i];
        return (float)(dot / (queryNorm * entry.Norm));
    }

    private static double Norm(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * (double)x;
        return Math.Sqrt(sum);
    }
}
