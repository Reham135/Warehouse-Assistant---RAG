using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Domain;
using WarehouseAssistant.Eval;
using WarehouseAssistant.Infrastructure.Memory;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

public class InMemoryVectorStoreTests
{
    private static IndexedChunk Item(string doc, int index, float[] vector, string key = "k") =>
        new(new Chunk(IdFor(doc, index), doc, index, "H", $"{doc}#{index}", "h"), vector, key);

    private static Guid IdFor(string doc, int index) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{doc}#{index}")).AsSpan(0, 16));

    [Fact]
    public async Task Search_returns_the_most_similar_first_with_cosine_scores()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("a.md", 0, [1, 0]), Item("b.md", 0, [1, 1]), Item("c.md", 0, [0, 1])], default);

        var hits = await store.SearchAsync(new float[] { 1, 0 }, 3, default);

        Assert.Equal(["a.md", "b.md", "c.md"], hits.Select(h => h.Chunk.DocumentPath));
        Assert.Equal(1.0f, hits[0].Score, 4);
        Assert.Equal(MathF.Sqrt(0.5f), hits[1].Score, 4);
        Assert.Equal(0.0f, hits[2].Score, 4);
    }

    [Fact]
    public async Task Score_is_scale_invariant_like_cosine_distance()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("a.md", 0, [10, 0])], default);
        var hit = Assert.Single(await store.SearchAsync(new float[] { 0.001f, 0 }, 1, default));
        Assert.Equal(1.0f, hit.Score, 4);
    }

    [Fact]
    public async Task Search_honours_k_and_handles_an_empty_store()
    {
        var store = new InMemoryVectorStore();
        Assert.Empty(await store.SearchAsync(new float[] { 1, 0 }, 5, default));

        await store.UpsertAsync([Item("a.md", 0, [1, 0]), Item("b.md", 0, [1, 0.1f]), Item("c.md", 0, [1, 0.2f])], default);
        Assert.Equal(2, (await store.SearchAsync(new float[] { 1, 0 }, 2, default)).Count);
        Assert.Equal(3, (await store.SearchAsync(new float[] { 1, 0 }, 50, default)).Count);
    }

    [Fact]
    public async Task Exact_ties_are_ordered_deterministically()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("b.md", 0, [1, 0]), Item("a.md", 1, [1, 0]), Item("a.md", 0, [1, 0])], default);

        var hits = await store.SearchAsync(new float[] { 1, 0 }, 3, default);

        Assert.Equal([("a.md", 0), ("a.md", 1), ("b.md", 0)], hits.Select(h => (h.Chunk.DocumentPath, h.Chunk.Index)));
    }

    [Fact]
    public async Task Upserting_the_same_id_replaces_the_vector()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("a.md", 0, [1, 0], key: "old")], default);
        await store.UpsertAsync([Item("a.md", 0, [0, 1], key: "new")], default);

        var hit = Assert.Single(await store.SearchAsync(new float[] { 0, 1 }, 5, default));
        Assert.Equal(1.0f, hit.Score, 4);
        Assert.Equal("new", Assert.Single((await store.GetEmbedKeysAsync("a.md", default)).Values));
    }

    [Fact]
    public async Task The_store_keeps_its_own_copy_of_the_vector()
    {
        var store = new InMemoryVectorStore();
        var buffer = new float[] { 1, 0 };
        await store.UpsertAsync([Item("a.md", 0, buffer)], default);

        buffer[0] = 0; buffer[1] = 1;   // a caller reusing its buffer must not corrupt the index

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0 }, 1, default));
        Assert.Equal(1.0f, hit.Score, 4);
    }

    [Fact]
    public async Task Delete_and_document_queries_work()
    {
        var store = new InMemoryVectorStore();
        var a0 = Item("a.md", 0, [1, 0]); var a1 = Item("a.md", 1, [0, 1]); var b0 = Item("b.md", 0, [1, 1]);
        await store.UpsertAsync([a0, a1, b0], default);

        Assert.Equal(["a.md", "b.md"], (await store.ListDocumentPathsAsync(default)).Order());
        Assert.Equal(2, (await store.GetEmbedKeysAsync("a.md", default)).Count);
        Assert.Empty(await store.GetEmbedKeysAsync("missing.md", default));

        await store.DeleteAsync([a0.Chunk.Id, Guid.NewGuid()], default);   // unknown ids are ignored

        Assert.Single(await store.GetEmbedKeysAsync("a.md", default));
    }

    [Fact]
    public async Task A_zero_vector_scores_zero_instead_of_producing_nan()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("a.md", 0, [0, 0]), Item("b.md", 0, [1, 0])], default);

        var hits = await store.SearchAsync(new float[] { 1, 0 }, 2, default);

        Assert.All(hits, h => Assert.False(float.IsNaN(h.Score)));
        Assert.Equal(0f, hits.Single(h => h.Chunk.DocumentPath == "a.md").Score);
        Assert.Equal(0f, (await store.SearchAsync(new float[] { 0, 0 }, 2, default)).First().Score);
    }

    [Fact]
    public async Task A_query_of_the_wrong_size_fails_loudly()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Item("a.md", 0, [1, 0, 0])], default);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SearchAsync(new float[] { 1, 0 }, 1, default));
        Assert.Contains("dimensions", ex.Message);
    }

    [Fact]
    public async Task K_must_be_positive() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new InMemoryVectorStore().SearchAsync(new float[] { 1 }, 0, default));

    [Fact]
    public async Task Concurrent_writes_and_searches_do_not_fail_or_lose_data()
    {
        var store = new InMemoryVectorStore();
        var writers = Enumerable.Range(0, 40).Select(i => Task.Run(() => store.UpsertAsync([Item($"d{i % 8}.md", i, [1, i])], default)));
        var readers = Enumerable.Range(0, 40).Select(_ => Task.Run(() => store.SearchAsync(new float[] { 1, 1 }, 5, default)));

        await Task.WhenAll(writers.Concat<Task>(readers));

        Assert.Equal(5, (await store.SearchAsync(new float[] { 1, 1 }, 5, default)).Count);
        Assert.Equal(8, (await store.ListDocumentPathsAsync(default)).Count);
    }

    [Fact]
    public async Task Ingestion_over_the_real_in_memory_store_is_idempotent_and_removes_stale_chunks()
    {
        var dir = Directory.CreateTempSubdirectory("mem-ingest").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "one.md"), "# Doc\n\n## A\n\nalpha\n\n## B\n\nbeta\n");
            var store = new InMemoryVectorStore();
            var embedder = new KeywordEmbedder();
            var svc = new IngestionService(store, embedder, Opts.Create(new RagOptions()),
                Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions }),
                Opts.Create(new PathsOptions { DocumentsPath = dir }), NullLogger<IngestionService>.Instance);

            var first = await svc.IngestAsync(default);
            var second = await svc.IngestAsync(default);
            File.WriteAllText(Path.Combine(dir, "one.md"), "# Doc\n\n## A\n\nalpha\n");
            var third = await svc.IngestAsync(default);

            Assert.Equal(2, first.ChunksEmbedded);
            Assert.Equal(0, second.ChunksEmbedded);
            Assert.Equal(1, third.ChunksDeleted);
            Assert.Single(await store.GetEmbedKeysAsync("one.md", default));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class DotEnvFileTests
{
    [Fact]
    public void Parses_keys_values_comments_blank_lines_and_export_prefixes()
    {
        var text = """
            # a comment

            Embedding__Model=gemini-embedding-001
            export Chat__Model=openai/gpt-oss-120b
              Spaced__Key =  spaced value
            """;

        var values = DotEnvFile.Parse(text);

        Assert.Equal("gemini-embedding-001", values["Embedding:Model"]);
        Assert.Equal("openai/gpt-oss-120b", values["Chat:Model"]);
        Assert.Equal("spaced value", values["Spaced:Key"]);
        Assert.Equal(3, values.Count);
    }

    [Fact]
    public void Double_underscores_become_configuration_section_separators()
    {
        Assert.Equal("v", DotEnvFile.Parse("A__B__C=v")["A:B:C"]);
    }

    [Fact]
    public void Values_may_contain_equals_signs_and_be_quoted()
    {
        var v = DotEnvFile.Parse("Embedding__Endpoint=https://x.example/v1?key=abc\nQ1=\"quoted value\"\nQ2='single'");
        Assert.Equal("https://x.example/v1?key=abc", v["Embedding:Endpoint"]);
        Assert.Equal("quoted value", v["Q1"]);
        Assert.Equal("single", v["Q2"]);
    }

    [Fact]
    public void An_empty_value_is_an_empty_string_so_it_can_switch_a_default_off()
    {
        Assert.Equal("", DotEnvFile.Parse("Embedding__DocumentPrefix=")["Embedding:DocumentPrefix"]);
    }

    [Fact]
    public void Windows_line_endings_are_handled()
    {
        var v = DotEnvFile.Parse("A=1\r\nB=2\r\n");
        Assert.Equal("1", v["A"]);
        Assert.Equal("2", v["B"]);
    }

    [Fact]
    public void A_malformed_line_is_reported_by_number_without_echoing_its_content()
    {
        var ex = Assert.Throws<FormatException>(() => DotEnvFile.Parse("OK=1\nsuper-secret-token-without-equals\n"));
        Assert.Contains("Line 2", ex.Message);
        Assert.DoesNotContain("super-secret", ex.Message);
    }

    [Fact]
    public void The_example_file_shipped_with_the_repo_parses_and_contains_no_secrets()
    {
        var values = DotEnvFile.Load(RepoRoot.Find(".env.eval.example"));

        Assert.Contains("Embedding:Model", values.Keys);
        Assert.Equal("", values["Embedding:ApiKey"]);
        Assert.Equal("", values["Chat:ApiKey"]);
    }

    [Fact]
    public void The_real_env_file_is_git_ignored()
    {
        var ignore = File.ReadAllLines(RepoRoot.Find(".gitignore")).Select(l => l.Trim()).ToList();
        Assert.Contains(".env.eval", ignore);
        Assert.Contains(".env", ignore);
    }
}

public class StoreOptionTests
{
    [Fact]
    public void Store_defaults_to_qdrant_and_accepts_memory()
    {
        Assert.Equal("qdrant", RunOptions.Parse([]).Store);
        Assert.Equal("memory", RunOptions.Parse(["--store", "MEMORY"]).Store);
    }

    [Fact]
    public void An_unknown_store_is_rejected() =>
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--store", "pinecone"]));

    [Fact]
    public void Check_is_a_flag() => Assert.True(RunOptions.Parse(["--check"]).Check);
}
