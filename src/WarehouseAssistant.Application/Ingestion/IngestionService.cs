using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Chunking;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Application.Ingestion;

public sealed record IngestionReport(
    int DocumentsFound,
    int DocumentsRemoved,
    int ChunksTotal,
    int ChunksEmbedded,
    int ChunksUnchanged,
    int ChunksDeleted,
    long ElapsedMs);

public sealed class IngestionAlreadyRunningException : Exception
{
    public IngestionAlreadyRunningException() : base("An ingestion run is already in progress.") { }
}

/// <summary>
/// Folder -> chunks -> embeddings -> vector store, idempotently.
///
/// Idempotency rests on two things: chunk ids are deterministic (document path + index), so re-runs upsert the same
/// points; and each point stores an EmbedKey, so unchanged chunks are not re-embedded (saves cost and time).
/// Ordering is upsert-then-delete, so a failure part-way leaves extra stale chunks rather than missing ones.
/// </summary>
public sealed class IngestionService(
    IVectorStore store,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IOptions<RagOptions> rag,
    IOptions<EmbeddingOptions> embedding,
    IOptions<PathsOptions> paths,
    ILogger<IngestionService> logger)
{
    private const int EmbeddingBatchSize = 32;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IngestionReport> IngestAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new IngestionAlreadyRunningException();
        try { return await RunAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task<IngestionReport> RunAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var r = rag.Value;
        var e = embedding.Value;

        var documents = DocumentLoader.Load(paths.Value.DocumentsPath);
        await store.EnsureReadyAsync(ct);

        // Documents deleted from disk: remove their chunks.
        var onDisk = documents.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        var removed = (await store.ListDocumentPathsAsync(ct)).Where(p => !onDisk.Contains(p)).ToList();
        var deleted = 0;
        foreach (var path in removed)
        {
            var ids = (await store.GetEmbedKeysAsync(path, ct)).Keys.ToList();
            await store.DeleteAsync(ids, ct);
            deleted += ids.Count;
        }

        int total = 0, embedded = 0, unchanged = 0;
        foreach (var doc in documents)
        {
            var chunks = MarkdownChunker.Chunk(doc.Path, doc.Content, r.ChunkSizeTokens, r.OverlapPercent, r.MergeSmallSections);
            var existing = await store.GetEmbedKeysAsync(doc.Path, ct);

            var pending = chunks
                .Select(c => (Chunk: c, Key: EmbedKey(e.DocumentPrefix, c)))
                .Where(x => !existing.TryGetValue(x.Chunk.Id, out var stored) || stored != x.Key)
                .ToList();

            foreach (var batch in pending.Chunk(EmbeddingBatchSize))
            {
                var inputs = batch.Select(x => WithPrefix(e.DocumentPrefix, x.Chunk.EmbeddingText)).ToList();
                var vectors = await embedder.GenerateAsync(inputs, cancellationToken: ct);

                if (vectors.Count != batch.Length)
                    throw new InvalidOperationException($"Embedding provider returned {vectors.Count} vectors for {batch.Length} inputs.");
                if (vectors.Any(v => v.Vector.Length != e.Dimensions))
                    throw new InvalidOperationException(
                        $"Embedding model '{e.Model}' returned {vectors[0].Vector.Length} dimensions but Embedding:Dimensions is {e.Dimensions}.");

                await store.UpsertAsync(
                    batch.Select((x, i) => new IndexedChunk(x.Chunk, vectors[i].Vector, x.Key)).ToList(), ct);
            }

            var stale = existing.Keys.Except(chunks.Select(c => c.Id)).ToList();
            if (stale.Count > 0) await store.DeleteAsync(stale, ct);

            total += chunks.Count;
            embedded += pending.Count;
            unchanged += chunks.Count - pending.Count;
            deleted += stale.Count;
            logger.LogInformation("Ingested {Document}: {Chunks} chunks, {Embedded} embedded, {Stale} stale removed",
                doc.Path, chunks.Count, pending.Count, stale.Count);
        }

        var report = new IngestionReport(documents.Count, removed.Count, total, embedded, unchanged, deleted, sw.ElapsedMilliseconds);
        logger.LogInformation("Ingestion complete {@Report}", report);
        return report;
    }

    /// <summary>Applied identically at ingest and query time (see retrieval) or similarity scores degrade.</summary>
    /// <summary>A whitespace-only prefix counts as none: PowerShell cannot set an environment variable to an empty string (it deletes it), so " " is the way to switch a configured prefix off there.</summary>
    public static string WithPrefix(string prefix, string text) => prefix.Trim() is { Length: > 0 } p ? $"{p} {text}" : text;

    private static string EmbedKey(string prefix, Chunk chunk) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{prefix.Trim()}|{chunk.ContentHash}"))).ToLowerInvariant();
}
