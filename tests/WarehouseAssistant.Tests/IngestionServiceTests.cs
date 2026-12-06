using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

public sealed class FakeVectorStore : IVectorStore
{
    public Dictionary<Guid, IndexedChunk> Points { get; } = new();
    public int EnsureCalls { get; private set; }

    public Task EnsureReadyAsync(CancellationToken ct) { EnsureCalls++; return Task.CompletedTask; }

    public Task<IReadOnlyDictionary<Guid, string>> GetEmbedKeysAsync(string documentPath, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(
            Points.Values.Where(p => p.Chunk.DocumentPath == documentPath).ToDictionary(p => p.Chunk.Id, p => p.EmbedKey));

    public Task<IReadOnlyCollection<string>> ListDocumentPathsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<string>>(Points.Values.Select(p => p.Chunk.DocumentPath).Distinct().ToList());

    public Task UpsertAsync(IReadOnlyList<IndexedChunk> chunks, CancellationToken ct)
    {
        foreach (var c in chunks) Points[c.Chunk.Id] = c;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        foreach (var id in ids) Points.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(ReadOnlyMemory<float> vector, int k, CancellationToken ct)
    {
        var q = vector.ToArray();
        IReadOnlyList<RetrievedChunk> hits = Points.Values
            .Select(p => new RetrievedChunk(p.Chunk, Cosine(q, p.Vector.Span)))
            .OrderByDescending(h => h.Score)
            .Take(k)
            .ToList();
        return Task.FromResult(hits);
    }

    private static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / (MathF.Sqrt(na) * MathF.Sqrt(nb));
    }
}

public sealed class FakeEmbedder(int dimensions = 4) : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<string> Inputs { get; } = new();
    public List<int> BatchSizes { get; } = new();
    public int Dimensions { get; set; } = dimensions;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        Inputs.AddRange(list);
        BatchSizes.Add(list.Count);
        var result = new GeneratedEmbeddings<Embedding<float>>(
            list.Select(v => new Embedding<float>(Enumerable.Repeat((float)v.Length, Dimensions).ToArray())));
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

public sealed class IngestionServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ingest-test").FullName;
    private readonly FakeVectorStore _store = new();
    private readonly FakeEmbedder _embedder = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private IngestionService Service(string documentPrefix = "") => new(
        _store, _embedder,
        Opts.Create(new RagOptions { ChunkSizeTokens = 400, OverlapPercent = 15 }),
        Opts.Create(new EmbeddingOptions { Model = "fake", Dimensions = 4, DocumentPrefix = documentPrefix }),
        Opts.Create(new PathsOptions { DocumentsPath = _dir }),
        NullLogger<IngestionService>.Instance);

    private void Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // Two sections, no body under the H1 => exactly two chunks per document.
    private static string Doc(string a, string b) => $"# Doc\n\n## A\n\n{a}\n\n## B\n\n{b}\n";

    [Fact]
    public async Task First_run_embeds_and_stores_every_chunk()
    {
        Write("one.md", Doc("alpha", "beta"));
        Write("sub/two.md", Doc("gamma", "delta"));

        var report = await Service().IngestAsync(default);

        Assert.Equal(2, report.DocumentsFound);
        Assert.Equal(4, report.ChunksTotal);
        Assert.Equal(4, report.ChunksEmbedded);
        Assert.Equal(0, report.ChunksUnchanged);
        Assert.Equal(4, _store.Points.Count);
        Assert.Contains(_store.Points.Values, p => p.Chunk.DocumentPath == "sub/two.md");
        Assert.Equal(1, _store.EnsureCalls);
    }

    [Fact]
    public async Task Second_run_is_idempotent_and_embeds_nothing()
    {
        Write("one.md", Doc("alpha", "beta"));
        var svc = Service();
        await svc.IngestAsync(default);
        var idsAfterFirst = _store.Points.Keys.OrderBy(x => x).ToList();
        var inputsAfterFirst = _embedder.Inputs.Count;

        var report = await svc.IngestAsync(default);

        Assert.Equal(0, report.ChunksEmbedded);
        Assert.Equal(report.ChunksTotal, report.ChunksUnchanged);
        Assert.Equal(inputsAfterFirst, _embedder.Inputs.Count);
        Assert.Equal(idsAfterFirst, _store.Points.Keys.OrderBy(x => x).ToList());
    }

    [Fact]
    public async Task Editing_one_section_re_embeds_only_that_chunk()
    {
        Write("one.md", Doc("alpha", "beta"));
        var svc = Service();
        await svc.IngestAsync(default);

        Write("one.md", Doc("alpha", "beta CHANGED"));
        var report = await svc.IngestAsync(default);

        Assert.Equal(1, report.ChunksEmbedded);
        Assert.Equal(1, report.ChunksUnchanged);
        Assert.Contains(_store.Points.Values, p => p.Chunk.Text.Contains("CHANGED"));
        Assert.Equal(2, _store.Points.Count);
    }

    [Fact]
    public async Task Shrinking_a_document_deletes_stale_chunks()
    {
        Write("one.md", Doc("alpha", "beta"));
        var svc = Service();
        await svc.IngestAsync(default);
        Assert.Equal(2, _store.Points.Count);

        Write("one.md", "# Doc\n\n## A\n\nalpha\n");
        var report = await svc.IngestAsync(default);

        Assert.Single(_store.Points);
        Assert.Equal(1, report.ChunksDeleted);
    }

    [Fact]
    public async Task Deleting_a_document_from_disk_removes_its_chunks()
    {
        Write("keep.md", Doc("alpha", "beta"));
        Write("gone.md", Doc("gamma", "delta"));
        var svc = Service();
        await svc.IngestAsync(default);

        File.Delete(Path.Combine(_dir, "gone.md"));
        var report = await svc.IngestAsync(default);

        Assert.Equal(1, report.DocumentsRemoved);
        Assert.Equal(2, report.ChunksDeleted);
        Assert.DoesNotContain(_store.Points.Values, p => p.Chunk.DocumentPath == "gone.md");
        Assert.Contains(_store.Points.Values, p => p.Chunk.DocumentPath == "keep.md");
    }

    [Fact]
    public async Task Changing_the_embedding_prefix_re_embeds_everything_and_applies_it()
    {
        Write("one.md", Doc("alpha", "beta"));
        await Service(documentPrefix: "").IngestAsync(default);

        var report = await Service(documentPrefix: "search_document:").IngestAsync(default);

        Assert.Equal(report.ChunksTotal, report.ChunksEmbedded);
        Assert.All(_embedder.Inputs.TakeLast(report.ChunksTotal), i => Assert.StartsWith("search_document: ", i));
    }

    [Theory]
    [InlineData("", "text")]
    [InlineData(" ", "text")]
    [InlineData("   ", "text")]
    [InlineData("search_query:", "search_query: text")]
    [InlineData(" search_query: ", "search_query: text")]
    public void A_blank_prefix_means_no_prefix_and_others_are_joined_with_one_space(string prefix, string expected) =>
        Assert.Equal(expected, IngestionService.WithPrefix(prefix, "text"));

    [Fact]
    public async Task Blank_and_empty_prefixes_are_equivalent_so_switching_between_them_does_not_re_embed()
    {
        Write("one.md", Doc("alpha", "beta"));
        await Service(documentPrefix: "").IngestAsync(default);

        var report = await Service(documentPrefix: " ").IngestAsync(default);

        Assert.Equal(0, report.ChunksEmbedded);
    }

    [Fact]
    public async Task Embeddings_are_sent_in_batches_of_at_most_32()
    {
        var sections = string.Concat(Enumerable.Range(0, 70).Select(i => $"## S{i}\n\ntext {i}\n\n"));
        Write("big.md", "# Doc\n\n" + sections);

        await Service().IngestAsync(default);

        Assert.Equal([32, 32, 6], _embedder.BatchSizes);
    }

    [Fact]
    public async Task Wrong_embedding_dimensions_fail_loudly_and_store_nothing()
    {
        Write("one.md", Doc("alpha", "beta"));
        _embedder.Dimensions = 7;   // service is configured for 4

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().IngestAsync(default));

        Assert.Contains("dimensions", ex.Message);
        Assert.Empty(_store.Points);
    }

    [Fact]
    public async Task Missing_documents_folder_throws()
    {
        Directory.Delete(_dir, true);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Service().IngestAsync(default));
    }

    [Fact]
    public async Task Concurrent_ingestion_is_rejected()
    {
        Write("one.md", Doc("alpha", "beta"));
        var release = new TaskCompletionSource();
        var blocking = new BlockingEmbedder(release.Task);
        var svc = new IngestionService(_store, blocking,
            Opts.Create(new RagOptions()),
            Opts.Create(new EmbeddingOptions { Model = "fake", Dimensions = 4 }),
            Opts.Create(new PathsOptions { DocumentsPath = _dir }),
            NullLogger<IngestionService>.Instance);

        var first = svc.IngestAsync(default);
        await blocking.Started.Task;
        await Assert.ThrowsAsync<IngestionAlreadyRunningException>(() => svc.IngestAsync(default));

        release.SetResult();
        await first;
    }

    private sealed class BlockingEmbedder(Task release) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public TaskCompletionSource Started { get; } = new();

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await release;
            return new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[4])));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
