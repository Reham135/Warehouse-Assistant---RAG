using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Application.Retrieval;

/// <param name="Hits">The raw top-k from the store, highest score first. The eval harness measures this.</param>
/// <param name="Relevant">Hits at or above MinScore. Only these reach the model; if empty, we decline without calling it.</param>
public sealed record RetrievalResult(
    IReadOnlyList<RetrievedChunk> Hits,
    IReadOnlyList<RetrievedChunk> Relevant,
    long EmbedMs,
    long SearchMs);

/// <summary>Question -> embedding -> similarity search -> relevance cut-off.</summary>
public sealed class RetrievalService(
    IVectorStore store,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IOptions<RagOptions> rag,
    IOptions<EmbeddingOptions> embedding)
{
    public async Task<RetrievalResult> RetrieveAsync(string question, CancellationToken ct, int? topK = null)
    {
        var sw = Stopwatch.StartNew();
        // Same task prefix convention as ingestion, or query and document vectors live in subtly different spaces.
        var input = IngestionService.WithPrefix(embedding.Value.QueryPrefix, question.Trim());
        var vectors = await embedder.GenerateAsync([input], cancellationToken: ct);
        var embedMs = sw.ElapsedMilliseconds;

        sw.Restart();
        var hits = await store.SearchAsync(vectors[0].Vector, topK ?? rag.Value.TopK, ct);
        var searchMs = sw.ElapsedMilliseconds;

        var min = rag.Value.MinScore;
        return new RetrievalResult(hits, hits.Where(h => h.Score >= min).ToList(), embedMs, searchMs);
    }
}
