using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

/// <summary>Real ingestion + retrieval + answer services over fakes for the store, embedder and model.</summary>
public sealed class RetrievalAndAnswerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rag-test").FullName;
    private readonly FakeVectorStore _store = new();
    private readonly KeywordEmbedder _embedder = new();

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task SeedAsync(string queryPrefix = "", string docPrefix = "")
    {
        File.WriteAllText(Path.Combine(_dir, "damage.md"),
            "# Damaged Goods\n\n## Quarantine\n\nDamaged stock stays in cage Q-1 for fourteen days maximum before disposition.\n\n" +
            "## Claims\n\nCarrier claim notice for visible damage within forty eight hours of delivery.\n");
        File.WriteAllText(Path.Combine(_dir, "returns.md"),
            "# Returns\n\n## Window\n\nCustomers may return products within thirty days of delivery with an RMA number.\n");
        File.WriteAllText(Path.Combine(_dir, "hazmat.md"),
            "# Hazmat\n\n## Spills\n\nLarge chemical spills require evacuation and calling extension four hundred.\n");

        await new IngestionService(_store, _embedder, Opts.Create(new RagOptions()),
            Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions, DocumentPrefix = docPrefix, QueryPrefix = queryPrefix }),
            Opts.Create(new PathsOptions { DocumentsPath = _dir }), NullLogger<IngestionService>.Instance).IngestAsync(default);
    }

    private RetrievalService Retrieval(int topK = 3, double minScore = 0, string queryPrefix = "") => new(
        _store, _embedder,
        Opts.Create(new RagOptions { TopK = topK, MinScore = minScore }),
        Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions, QueryPrefix = queryPrefix }));

    private AnswerService Answers(FakeChatClient chat, double minScore = 0) => new(
        Retrieval(minScore: minScore), chat, new WarehouseAssistant.Infrastructure.Privacy.RegexPiiRedactor(), new InMemoryAuditLog(),
        Opts.Create(new ChatModelOptions { Temperature = 0f, MaxOutputTokens = 500 }),
        NullLogger<AnswerService>.Instance);

    // ---- retrieval ----

    [Fact]
    public async Task Most_similar_chunk_ranks_first()
    {
        await SeedAsync();
        var r = await Retrieval().RetrieveAsync("how many days can damaged stock stay in quarantine cage", default);

        Assert.Equal("damage.md", r.Hits[0].Chunk.DocumentPath);
        Assert.Equal("Damaged Goods > Quarantine", r.Hits[0].Chunk.HeadingPath);
        Assert.Equal(r.Hits.OrderByDescending(h => h.Score).Select(h => h.Chunk.Id), r.Hits.Select(h => h.Chunk.Id));
    }

    [Fact]
    public async Task Returns_at_most_top_k_hits()
    {
        await SeedAsync();
        Assert.Equal(2, (await Retrieval(topK: 2).RetrieveAsync("delivery", default)).Hits.Count);
        Assert.Equal(4, (await Retrieval(topK: 10).RetrieveAsync("delivery", default)).Hits.Count);   // only 4 chunks exist
    }

    [Fact]
    public async Task Top_k_override_is_honoured_for_the_eval_harness()
    {
        await SeedAsync();
        Assert.Single((await Retrieval(topK: 3).RetrieveAsync("delivery", default, topK: 1)).Hits);
    }

    [Fact]
    public async Task Min_score_separates_relevant_from_raw_hits()
    {
        await SeedAsync();
        var r = await Retrieval(topK: 4, minScore: 0.3).RetrieveAsync("return products within thirty days with an RMA number", default);

        Assert.Equal(4, r.Hits.Count);                    // raw top-k is always reported
        Assert.All(r.Relevant, h => Assert.True(h.Score >= 0.3f));
        Assert.True(r.Relevant.Count < r.Hits.Count);
        Assert.Equal("returns.md", r.Relevant[0].Chunk.DocumentPath);
    }

    [Fact]
    public async Task Query_with_no_shared_vocabulary_has_nothing_relevant_at_a_positive_threshold()
    {
        await SeedAsync();
        var r = await Retrieval(minScore: 0.05).RetrieveAsync("zebra giraffe savannah", default);
        Assert.True(r.Relevant.Count == 0,
            string.Join("; ", r.Hits.Select(h => $"{h.Chunk.HeadingPath}={h.Score:F4}")));
    }

    [Fact]
    public async Task Query_prefix_is_applied_to_the_question_only()
    {
        await SeedAsync(queryPrefix: "search_query:", docPrefix: "search_document:");
        _embedder.Inputs.Clear();

        await Retrieval(queryPrefix: "search_query:").RetrieveAsync("  carrier claim deadline  ", default);

        Assert.Equal(["search_query: carrier claim deadline"], _embedder.Inputs);
    }

    // ---- answering ----

    [Fact]
    public async Task Nothing_relevant_declines_without_calling_the_model()
    {
        await SeedAsync();
        var chat = new FakeChatClient("should never be used");

        var o = await Answers(chat, minScore: 0.9).AskAsync("zebra giraffe savannah", default);

        Assert.True(o.Result.Declined);
        Assert.Equal("no_relevant_chunks", o.DeclineReason);
        Assert.Equal(AnswerService.DeclineMessage, o.Result.Answer);
        Assert.Empty(o.Result.Citations);
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task Model_sentinel_is_treated_as_a_decline_even_with_decoration()
    {
        await SeedAsync();
        foreach (var reply in new[] { "NOT_COVERED", " not_covered. ", "**NOT_COVERED**", "`NOT_COVERED`" })
        {
            var o = await Answers(new FakeChatClient(reply)).AskAsync("carrier claim deadline for damage", default);
            Assert.True(o.Result.Declined, reply);
            Assert.Equal("model_declined", o.DeclineReason);
        }
    }

    [Fact]
    public async Task Valid_citations_map_back_to_the_retrieved_chunks()
    {
        await SeedAsync();
        var chat = new FakeChatClient("Notify the carrier within 48 hours [1].", new UsageDetails { InputTokenCount = 321, OutputTokenCount = 12 });

        var o = await Answers(chat).AskAsync("carrier claim notice for visible damage within forty eight hours", default);

        Assert.False(o.Result.Declined);
        var citation = Assert.Single(o.Result.Citations);
        Assert.Equal(1, citation.Number);
        Assert.Equal(o.Retrieval.Relevant[0].Chunk.Id, citation.ChunkId);
        Assert.Equal("damage.md", citation.DocumentPath);
        Assert.Null(o.Result.Warning);
        Assert.Equal(321, o.InputTokens);
        Assert.Equal(12, o.OutputTokens);
    }

    [Fact]
    public async Task Invented_citation_numbers_are_dropped_and_leave_a_warning_when_none_remain()
    {
        await SeedAsync();
        var o = await Answers(new FakeChatClient("It is 48 hours [99].")).AskAsync("carrier claim notice for damage", default);

        Assert.False(o.Result.Declined);
        Assert.Empty(o.Result.Citations);
        Assert.DoesNotContain("[99]", o.Result.Answer);
        Assert.NotNull(o.Result.Warning);
    }

    [Fact]
    public async Task Uncited_answer_is_flagged_not_presented_as_sourced()
    {
        await SeedAsync();
        var o = await Answers(new FakeChatClient("It is 48 hours.")).AskAsync("carrier claim notice for damage", default);
        Assert.Empty(o.Result.Citations);
        Assert.Contains("unverified", o.Result.Warning);
    }

    [Fact]
    public async Task The_internal_sentinel_never_leaks_into_a_partly_answerable_response()
    {
        await SeedAsync();
        var reply = "The cage holds damaged stock for fourteen days [1]. The carrier deadline is NOT_COVERED in the excerpts.";

        var o = await Answers(new FakeChatClient(reply)).AskAsync("quarantine cage days and carrier deadline", default);

        Assert.False(o.Result.Declined);                              // a partial answer is still an answer
        Assert.DoesNotContain("NOT_COVERED", o.Result.Answer);
        Assert.Contains("not covered by the documents", o.Result.Answer);
        Assert.Single(o.Result.Citations);                            // citations still resolve
    }

    [Fact]
    public async Task Reasoning_blocks_are_stripped_from_the_answer()
    {
        await SeedAsync();
        var o = await Answers(new FakeChatClient("<think>hmm, probably [1]\nmaybe</think>\nFourteen days [1].")).AskAsync("quarantine cage days", default);
        Assert.Equal("Fourteen days [1].", o.Result.Answer);
    }

    [Fact]
    public async Task Prompt_sent_to_the_model_contains_the_question_excerpts_and_configured_options()
    {
        await SeedAsync();
        var chat = new FakeChatClient("Fourteen days [1].");

        await Answers(chat).AskAsync("how long in quarantine cage", default);

        Assert.Equal(1, chat.Calls);
        Assert.Contains("Question: how long in quarantine cage", chat.LastMessages[1].Text);
        Assert.Contains("<excerpt id=\"1\"", chat.LastMessages[1].Text);
        Assert.Equal(0f, chat.LastOptions!.Temperature);
        Assert.Equal(500, chat.LastOptions.MaxOutputTokens);
    }

    [Fact]
    public async Task Provider_failures_propagate_instead_of_being_masked_as_declines()
    {
        await SeedAsync();
        var chat = new FakeChatClient("x") { Throw = new HttpRequestException("boom") };
        await Assert.ThrowsAsync<HttpRequestException>(() => Answers(chat).AskAsync("quarantine cage", default));
    }
}
