using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Application;

/// <param name="EmbedKey">Fingerprint of everything that determines the vector: chunk content + embedding prefix.
/// Ingestion re-embeds a chunk only when this differs from what is stored.</param>
public sealed record IndexedChunk(Chunk Chunk, ReadOnlyMemory<float> Vector, string EmbedKey);

/// <summary>
/// The seam between the pipeline and a vector database. Qdrant today; anything with upsert + similarity search tomorrow.
/// </summary>
public interface IVectorStore
{
    /// <summary>Creates the collection if it does not exist yet.</summary>
    Task EnsureReadyAsync(CancellationToken ct);

    /// <summary>chunk id -> EmbedKey for every chunk currently stored for a document.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetEmbedKeysAsync(string documentPath, CancellationToken ct);

    Task<IReadOnlyCollection<string>> ListDocumentPathsAsync(CancellationToken ct);

    Task UpsertAsync(IReadOnlyList<IndexedChunk> chunks, CancellationToken ct);

    Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Top-k by cosine similarity, highest score first. Scores are NOT calibrated across embedding models.</summary>
    Task<IReadOnlyList<RetrievedChunk>> SearchAsync(ReadOnlyMemory<float> vector, int k, CancellationToken ct);
}
