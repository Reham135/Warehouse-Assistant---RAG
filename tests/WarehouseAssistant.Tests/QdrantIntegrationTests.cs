using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Qdrant.Client;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;
using WarehouseAssistant.Infrastructure.Memory;
using WarehouseAssistant.Infrastructure.Qdrant;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

/// <summary>
/// Where the tests look for Qdrant: localhost:6334 (gRPC) unless QDRANT_TEST_HOST / QDRANT_TEST_PORT say otherwise.
/// Start one with `docker compose up -d qdrant`. Without it the tests are SKIPPED, not failed.
/// </summary>
public static class TestQdrant
{
    public static string Host { get; } = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST") ?? "localhost";
    public static int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("QDRANT_TEST_PORT"), out var p) ? p : 6334;

    /// <summary>Every collection these tests create starts with this, and ONLY such collections are ever deleted.</summary>
    public const string PrefixStart = "it_test_";

    public static bool Available { get; } = Probe();

    private static bool Probe()
    {
        try
        {
            using var tcp = new TcpClient();
            return tcp.ConnectAsync(Host, Port).Wait(TimeSpan.FromSeconds(2)) && tcp.Connected;
        }
        catch (Exception) { return false; }
    }
}

public sealed class QdrantFactAttribute : FactAttribute
{
    public QdrantFactAttribute()
    {
        if (!TestQdrant.Available) Skip = $"Qdrant is not reachable at {TestQdrant.Host}:{TestQdrant.Port} (run `docker compose up -d qdrant`).";
    }
}

/// <summary>Makes stores with a unique throwaway collection prefix, and deletes what it made, and only that.</summary>
public sealed class QdrantStoreFactory : IAsyncLifetime
{
    private readonly QdrantClient _client = new(TestQdrant.Host, TestQdrant.Port);
    private readonly List<QdrantVectorStore> _stores = new();
    private readonly string _prefix = TestQdrant.PrefixStart + Guid.NewGuid().ToString("N")[..8];

    public QdrantClient Client => _client;

    public QdrantVectorStore Create(int dimensions, string model = "test-model", string? prefixSuffix = null)
    {
        var store = new QdrantVectorStore(_client,
            // Unique per store unless a test deliberately shares one (prefixSuffix): the fixture is shared by every test in the class.
            Opts.Create(new QdrantOptions { CollectionPrefix = _prefix + (prefixSuffix ?? "_" + Guid.NewGuid().ToString("N")[..8]) }),
            Opts.Create(new EmbeddingOptions { Model = model, Dimensions = dimensions }));
        _stores.Add(store);
        return store;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (!TestQdrant.Available) { _client.Dispose(); return; }
        foreach (var name in _stores.Select(s => s.CollectionName).Distinct().Where(n => n.StartsWith(TestQdrant.PrefixStart, StringComparison.Ordinal)))
        {
            try { await _client.DeleteCollectionAsync(name); } catch (Exception) { /* already gone */ }
        }
        _client.Dispose();
    }
}

/// <summary>
/// The Qdrant implementation of IVectorStore, against a real Qdrant. The comparison with the exact in-memory store is the
/// important one: the evaluation numbers were measured with the in-memory store, so they carry over only if the two agree.
/// </summary>
public sealed class QdrantVectorStoreTests : IClassFixture<QdrantStoreFactory>
{
    private readonly QdrantStoreFactory _factory;
    public QdrantVectorStoreTests(QdrantStoreFactory factory) => _factory = factory;

    private static Guid IdFor(string doc, int index) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{doc}#{index}")).AsSpan(0, 16));

    private static IndexedChunk Item(string doc, int index, float[] vector, string key = "k", string? text = null, string heading = "H") =>
        new(new Chunk(IdFor(doc, index), doc, index, heading, text ?? $"{doc}#{index}", "hash"), vector, key);

    private static float[] Vec(Random r, int dims) => Enumerable.Range(0, dims).Select(_ => (float)(r.NextDouble() * 2 - 1)).ToArray();

    private async Task<QdrantVectorStore> Ready(int dims, string model = "test-model", string? suffix = null)
    {
        var store = _factory.Create(dims, model, suffix);
        await store.EnsureReadyAsync(default);
        return store;
    }

    [QdrantFact]
    public async Task The_collection_is_named_after_the_model_and_its_size_so_vector_spaces_never_mix()
    {
        var a = _factory.Create(8, "Model A/v1");
        var b = _factory.Create(16, "Model A/v1");

        Assert.EndsWith("_Model_A_v1_8", a.CollectionName);
        Assert.EndsWith("_Model_A_v1_16", b.CollectionName);
        Assert.NotEqual(a.CollectionName, b.CollectionName);
        await Task.CompletedTask;
    }

    [QdrantFact]
    public async Task Creating_the_collection_is_idempotent_and_uses_cosine_with_the_configured_size()
    {
        var store = _factory.Create(8);

        await store.EnsureReadyAsync(default);
        await store.EnsureReadyAsync(default);   // second call must not throw or recreate

        var info = await _factory.Client.GetCollectionInfoAsync(store.CollectionName);
        Assert.Equal(8UL, info.Config.Params.VectorsConfig.Params.Size);
        Assert.Equal(global::Qdrant.Client.Grpc.Distance.Cosine, info.Config.Params.VectorsConfig.Params.Distance);
    }

    [QdrantFact]
    public async Task Two_embedding_setups_get_separate_collections()
    {
        var small = await Ready(4, "m", "_sep");
        var large = await Ready(8, "m", "_sep");
        await small.UpsertAsync([Item("a.md", 0, [1, 0, 0, 0])], default);

        Assert.Empty(await large.SearchAsync(new float[] { 1, 0, 0, 0, 0, 0, 0, 0 }, 5, default));
        Assert.Single(await small.SearchAsync(new float[] { 1, 0, 0, 0 }, 5, default));
    }

    [QdrantFact]
    public async Task A_payload_survives_the_round_trip_exactly()
    {
        var store = await Ready(8);
        var text = "Quarantine: 14 days. Zażółć gęślą jaźń 🚚\r\nSecond line\n\ttabbed \"quoted\" {json: [1,2]} " + new string('x', 20_000);
        var item = new IndexedChunk(new Chunk(IdFor("round.md", 7), "docs/round trip.md", 7, "Damaged > Carrier claims", text, "abc123"), new float[] { 1, 0, 0, 0, 0, 0, 0, 0 }, "key-1");
        await store.UpsertAsync([item], default);

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0, 0, 0, 0, 0 }, 1, default));

        Assert.Equal(item.Chunk, hit.Chunk);   // record equality: id, path, index, heading, text, hash
        Assert.Equal(1.0f, hit.Score, 3);
    }

    [QdrantFact]
    public async Task Upserting_the_same_id_replaces_the_chunk_instead_of_duplicating_it()
    {
        var store = await Ready(8);
        await store.UpsertAsync([Item("dup.md", 0, [1, 0, 0, 0, 0, 0, 0, 0], key: "old", text: "old text")], default);
        await store.UpsertAsync([Item("dup.md", 0, [1, 0, 0, 0, 0, 0, 0, 0], key: "new", text: "new text")], default);

        var hits = await store.SearchAsync(new float[] { 1, 0, 0, 0, 0, 0, 0, 0 }, 10, default);

        var only = Assert.Single(hits);
        Assert.Equal("new text", only.Chunk.Text);
        Assert.Equal("new", (await store.GetEmbedKeysAsync("dup.md", default)).Single().Value);
    }

    [QdrantFact]
    public async Task Embed_keys_and_document_paths_are_scoped_correctly()
    {
        var store = await Ready(8);
        float[] v = [1, 0, 0, 0, 0, 0, 0, 0];
        await store.UpsertAsync([Item("a.md", 0, v, "ka0"), Item("a.md", 1, v, "ka1"), Item("sub/b.md", 0, v, "kb0")], default);

        var a = await store.GetEmbedKeysAsync("a.md", default);

        Assert.Equal(2, a.Count);
        Assert.Equal(["ka0", "ka1"], a.OrderBy(x => x.Value).Select(x => x.Value));
        Assert.Equal("kb0", (await store.GetEmbedKeysAsync("sub/b.md", default)).Single().Value);
        Assert.Empty(await store.GetEmbedKeysAsync("missing.md", default));
        Assert.Equal(["a.md", "sub/b.md"], (await store.ListDocumentPathsAsync(default)).Order());
    }

    [QdrantFact]
    public async Task Deleting_removes_exactly_those_chunks_and_unknown_ids_are_harmless()
    {
        var store = await Ready(8);
        float[] v = [1, 0, 0, 0, 0, 0, 0, 0];
        await store.UpsertAsync([Item("a.md", 0, v), Item("a.md", 1, v), Item("a.md", 2, v)], default);

        await store.DeleteAsync([IdFor("a.md", 1), Guid.NewGuid()], default);   // one real id, one that never existed
        await store.DeleteAsync([], default);                                     // empty is a no-op

        var left = (await store.SearchAsync(v, 10, default)).Select(h => h.Chunk.Index).Order().ToList();
        Assert.Equal([0, 2], left);
    }

    [QdrantFact]
    public async Task More_than_one_page_of_points_is_read_completely()
    {
        var store = await Ready(8);
        var r = new Random(1);
        // Scrolling pages by 256, so 600 points needs three pages. A bug in the offset handling would silently drop chunks.
        var items = Enumerable.Range(0, 600).Select(i => Item("big.md", i, Vec(r, 8), $"k{i}")).ToList();
        for (var i = 0; i < items.Count; i += 100) await store.UpsertAsync(items.Skip(i).Take(100).ToList(), default);

        var keys = await store.GetEmbedKeysAsync("big.md", default);
        var paths = await store.ListDocumentPathsAsync(default);

        Assert.Equal(600, keys.Count);
        Assert.Equal(["big.md"], paths);
    }

    [QdrantFact]
    public async Task Search_returns_at_most_k_highest_first_and_copes_with_empty_and_small_collections()
    {
        var store = await Ready(8);
        float[] q = [1, 0, 0, 0, 0, 0, 0, 0];
        Assert.Empty(await store.SearchAsync(q, 5, default));

        await store.UpsertAsync([
            Item("a.md", 0, [1, 0, 0, 0, 0, 0, 0, 0]),
            Item("b.md", 0, [1, 1, 0, 0, 0, 0, 0, 0]),
            Item("c.md", 0, [0, 1, 0, 0, 0, 0, 0, 0])], default);

        var top2 = await store.SearchAsync(q, 2, default);
        var all = await store.SearchAsync(q, 50, default);

        Assert.Equal(["a.md", "b.md"], top2.Select(h => h.Chunk.DocumentPath));
        Assert.Equal(3, all.Count);
        Assert.Equal(all.OrderByDescending(h => h.Score).Select(h => h.Chunk.Id), all.Select(h => h.Chunk.Id));
        Assert.Equal(1.0f, all[0].Score, 3);
        Assert.Equal(MathF.Sqrt(0.5f), all[1].Score, 3);
        Assert.Equal(0.0f, all[2].Score, 3);
    }

    [QdrantFact]
    public async Task A_vector_of_the_wrong_size_is_rejected_loudly()
    {
        var store = await Ready(8);

        // A model swap that forgot to change the dimensions must fail, not silently store garbage.
        await Assert.ThrowsAnyAsync<Exception>(() => store.UpsertAsync([Item("w.md", 0, [1, 2, 3])], default));
    }

    /// <summary>
    /// The evaluation results (Hit@k, MRR, thresholds) were measured with the exact in-memory store. This is the test that says
    /// whether they transfer: on random data Qdrant must return the same chunks in the same order with the same scores.
    /// </summary>
    [QdrantFact]
    public async Task Qdrant_agrees_with_the_exact_in_memory_store_on_ranking_and_scores()
    {
        const int dims = 16;
        var qdrant = await Ready(dims);
        var exact = new InMemoryVectorStore();
        var r = new Random(42);
        var items = Enumerable.Range(0, 120).Select(i => Item($"doc{i % 7}.md", i, Vec(r, dims))).ToList();
        for (var i = 0; i < items.Count; i += 60)
        {
            await qdrant.UpsertAsync(items.Skip(i).Take(60).ToList(), default);
            await exact.UpsertAsync(items.Skip(i).Take(60).ToList(), default);
        }

        foreach (var _ in Enumerable.Range(0, 25))
        {
            var query = Vec(r, dims);
            var fromQdrant = await qdrant.SearchAsync(query, 5, default);
            var fromExact = await exact.SearchAsync(query, 5, default);

            Assert.Equal(fromExact.Select(h => h.Chunk.Id), fromQdrant.Select(h => h.Chunk.Id));
            foreach (var (e, q) in fromExact.Zip(fromQdrant)) Assert.Equal(e.Score, q.Score, 3);
        }
    }
}

/// <summary>The real ingestion pipeline writing to a real Qdrant: the idempotency promises must hold against the real database.</summary>
public sealed class QdrantIngestionTests : IClassFixture<QdrantStoreFactory>, IDisposable
{
    private readonly QdrantStoreFactory _factory;
    private readonly string _dir = Directory.CreateTempSubdirectory("qdrant-ingest").FullName;
    private readonly FakeEmbedder _embedder = new(8);

    public QdrantIngestionTests(QdrantStoreFactory factory) => _factory = factory;
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private IngestionService Service(IVectorStore store) => new(
        store, _embedder,
        Opts.Create(new RagOptions { ChunkSizeTokens = 400, OverlapPercent = 15 }),
        Opts.Create(new EmbeddingOptions { Model = "test-model", Dimensions = 8 }),
        Opts.Create(new PathsOptions { DocumentsPath = _dir }),
        NullLogger<IngestionService>.Instance);

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private static string Doc(string a, string b) => $"# Doc\n\n## A\n\n{a}\n\n## B\n\n{b}\n";

    [QdrantFact]
    public async Task Ingestion_into_Qdrant_is_idempotent_updates_only_what_changed_and_removes_deleted_documents()
    {
        var store = _factory.Create(8, "test-model", "_ingest");
        Write("one.md", Doc("alpha", "beta"));
        Write("two.md", Doc("gamma", "delta"));
        var service = Service(store);

        var first = await service.IngestAsync(default);
        var second = await service.IngestAsync(default);

        Assert.Equal(4, first.ChunksEmbedded);
        Assert.Equal(0, second.ChunksEmbedded);          // nothing changed, so nothing is re-embedded
        Assert.Equal(4, second.ChunksUnchanged);
        Assert.Equal(4, (await store.SearchAsync(new float[8].Select(_ => 1f).ToArray(), 50, default)).Count);   // and nothing was duplicated

        Write("one.md", Doc("alpha CHANGED", "beta"));
        File.Delete(Path.Combine(_dir, "two.md"));
        var third = await service.IngestAsync(default);

        Assert.Equal(1, third.ChunksEmbedded);           // only the edited section
        Assert.Equal(2, third.ChunksDeleted);            // the deleted document's chunks are gone
        Assert.Equal(["one.md"], await store.ListDocumentPathsAsync(default));
        var texts = (await store.SearchAsync(new float[8].Select(_ => 1f).ToArray(), 50, default)).Select(h => h.Chunk.Text).ToList();
        Assert.Contains(texts, t => t.Contains("alpha CHANGED"));
        Assert.DoesNotContain(texts, t => t.Contains("gamma"));
    }
}
