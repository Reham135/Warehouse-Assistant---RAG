using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Infrastructure.Qdrant;

public sealed partial class QdrantVectorStore(
    QdrantClient client,
    IOptions<QdrantOptions> qdrant,
    IOptions<EmbeddingOptions> embedding) : IVectorStore
{
    private const string DocumentPathField = "documentPath";
    private const string EmbedKeyField = "embedKey";

    /// <summary>
    /// {prefix}_{model}_{dims}. A collection's vector size is fixed, and vectors from different models are not comparable,
    /// so switching embedding model naturally targets a fresh collection instead of corrupting the old one.
    /// </summary>
    public string CollectionName { get; } =
        $"{qdrant.Value.CollectionPrefix}_{NonAlphanumeric().Replace(embedding.Value.Model, "_")}_{embedding.Value.Dimensions}";

    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (await client.CollectionExistsAsync(CollectionName, ct)) return;

        await client.CreateCollectionAsync(CollectionName,
            new VectorParams { Size = (ulong)embedding.Value.Dimensions, Distance = Distance.Cosine }, cancellationToken: ct);
        // Keyword index: per-document lookups and deletes stay fast as the corpus grows.
        await client.CreatePayloadIndexAsync(CollectionName, DocumentPathField, PayloadSchemaType.Keyword, cancellationToken: ct);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetEmbedKeysAsync(string documentPath, CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        await foreach (var point in ScrollAsync(Conditions.MatchKeyword(DocumentPathField, documentPath), EmbedKeyField, ct))
            result[Guid.Parse(point.Id.Uuid)] = point.Payload.TryGetValue(EmbedKeyField, out var v) ? v.StringValue : "";
        return result;
    }

    public async Task<IReadOnlyCollection<string>> ListDocumentPathsAsync(CancellationToken ct)
    {
        // Fine for a small corpus. At scale, keep a separate document registry instead of scanning payloads.
        var paths = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var point in ScrollAsync(filter: null, DocumentPathField, ct))
            if (point.Payload.TryGetValue(DocumentPathField, out var v)) paths.Add(v.StringValue);
        return paths;
    }

    public async Task UpsertAsync(IReadOnlyList<IndexedChunk> chunks, CancellationToken ct)
    {
        if (chunks.Count == 0) return;

        var points = chunks.Select(c =>
        {
            var p = new PointStruct { Id = c.Chunk.Id, Vectors = c.Vector.ToArray() };
            p.Payload[DocumentPathField] = c.Chunk.DocumentPath;
            p.Payload["headingPath"] = c.Chunk.HeadingPath;
            p.Payload["chunkIndex"] = c.Chunk.Index;
            p.Payload["text"] = c.Chunk.Text;
            p.Payload["contentHash"] = c.Chunk.ContentHash;
            p.Payload[EmbedKeyField] = c.EmbedKey;
            return p;
        }).ToList();

        await client.UpsertAsync(CollectionName, points, wait: true, cancellationToken: ct);
    }

    public async Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        await client.DeleteAsync(CollectionName, ids.ToList(), wait: true, cancellationToken: ct);
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(ReadOnlyMemory<float> vector, int k, CancellationToken ct)
    {
        var results = await client.QueryAsync(CollectionName, query: vector.ToArray(), limit: (ulong)k, payloadSelector: true, cancellationToken: ct);
        return results.Select(p => new RetrievedChunk(
            new Chunk(
                Guid.Parse(p.Id.Uuid),
                p.Payload[DocumentPathField].StringValue,
                (int)p.Payload["chunkIndex"].IntegerValue,
                p.Payload["headingPath"].StringValue,
                p.Payload["text"].StringValue,
                p.Payload["contentHash"].StringValue),
            p.Score)).ToList();
    }

    private async IAsyncEnumerable<RetrievedPoint> ScrollAsync(Filter? filter, string payloadField,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        PointId? offset = null;
        do
        {
            var page = await client.ScrollAsync(CollectionName, filter, limit: 256, offset: offset,
                payloadSelector: new WithPayloadSelector { Include = new PayloadIncludeSelector { Fields = { payloadField } } },
                cancellationToken: ct);
            foreach (var point in page.Result) yield return point;
            offset = page.NextPageOffset;
        } while (offset is not null);
    }

    [GeneratedRegex("[^a-zA-Z0-9]+")]
    private static partial Regex NonAlphanumeric();
}
