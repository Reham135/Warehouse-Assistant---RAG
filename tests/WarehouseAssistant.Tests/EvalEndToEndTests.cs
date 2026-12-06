using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Eval;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Memory;

namespace WarehouseAssistant.Tests;

/// <summary>
/// The REAL OpenAI client, redaction decorators, DI wiring, .env.eval loading, ingestion, in-memory store and eval runner,
/// talking HTTP to <see cref="FakeOpenAiServer"/>. This is the closest to a live run possible without external services.
/// It proves the plumbing and the wire format; it says nothing about retrieval quality, because the embedder is a toy.
/// </summary>
public sealed class EvalEndToEndTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;
    private readonly string _root = Directory.CreateTempSubdirectory("eval-e2e").FullName;

    public async Task InitializeAsync()
    {
        _server = await FakeOpenAiServer.StartAsync(dimensions: 2048);

        // A miniature repo root: same appsettings, same documents, a .env.eval pointing at the fake server.
        Directory.CreateDirectory(Path.Combine(_root, "src", "WarehouseAssistant.Api"));
        File.Copy(RepoRoot.Find("src", "WarehouseAssistant.Api", "appsettings.json"),
            Path.Combine(_root, "src", "WarehouseAssistant.Api", "appsettings.json"));
        Directory.CreateDirectory(Path.Combine(_root, "data", "documents"));
        foreach (var f in Directory.GetFiles(RepoRoot.Find("data", "documents"), "*.md"))
            File.Copy(f, Path.Combine(_root, "data", "documents", Path.GetFileName(f)));
        WriteEnv(dimensions: 2048);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_root, true);
    }

    private void WriteEnv(int dimensions, string chatKey = "test-chat-key") => File.WriteAllText(Path.Combine(_root, ".env.eval"), $"""
        Embedding__Endpoint={_server.BaseUrl}
        Embedding__ApiKey=test-embedding-key
        Embedding__Model=fake-embed
        Embedding__Dimensions={dimensions}
        Embedding__DocumentPrefix=
        Embedding__QueryPrefix=
        Embedding__MaxInputsPerMinute=0
        Embedding__ForbiddenRetries=0
        Chat__Endpoint={_server.BaseUrl}
        Chat__ApiKey={chatKey}
        Chat__Model=fake-chat
        """);

    private EvalRunner Runner() => new(_root, readEnvironment: false);
    private static EvalSet Set() => EvalSet.Load(RepoRoot.Find("data", "eval", "questions.json"));

    [Fact]
    public async Task A_full_retrieval_run_works_over_http_with_the_in_memory_store_and_env_file()
    {
        var report = await Runner().RunAsync(Set(), RunOptions.Parse(["--store", "memory"]), new Overrides(ChunkSize: 400, Merge: true), default);

        Assert.Equal("memory", report.Config.Store);
        Assert.Equal("fake-embed", report.Config.EmbeddingModel);       // came from .env.eval
        Assert.True(report.Config.ChunksInCorpus > 0);
        Assert.Equal(30, report.Questions.Count);
        Assert.Equal(25, report.Retrieval.Answerable);
        Assert.True(report.Retrieval.HitAtK[10] > 0.3, $"Hit@10 = {report.Retrieval.HitAtK[10]:P0}");
        Assert.NotNull(report.Decline.Threshold);
        Assert.Null(report.Answers);

        var embeddingCalls = _server.Requests.Where(r => r.Path == "/v1/embeddings").ToList();
        Assert.NotEmpty(embeddingCalls);
        Assert.All(embeddingCalls, r => Assert.Equal("fake-embed", r.Body!.Value.GetProperty("model").GetString()));
    }

    [Fact]
    public async Task The_answers_mode_runs_through_the_real_chat_client_and_scores_citations()
    {
        var report = await Runner().RunAsync(Set(), RunOptions.Parse(["--store", "memory", "--answers"]), new Overrides(ChunkSize: 400), default);

        var answers = report.Answers!;
        Assert.Equal(30, answers.Asked);
        Assert.Equal(0, answers.Errors);
        Assert.Equal(1.0, answers.ValidCitationRate);          // the fake always cites [1], which exists
        Assert.Equal(120, answers.AvgInputTokens);              // usage flows from the provider response to the report
        Assert.Equal(7, answers.AvgOutputTokens);

        var chat = _server.Requests.Where(r => r.Path == "/v1/chat/completions").ToList();
        Assert.Equal(30, chat.Count);
        var first = chat[0].Body!.Value;
        Assert.Equal("fake-chat", first.GetProperty("model").GetString());
        Assert.Equal("system", first.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal(0, first.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public async Task Check_passes_with_a_good_configuration_and_exercises_embedding_and_chat()
    {
        Assert.True(await Runner().CheckAsync(new Overrides(), inMemoryStore: true, default));

        Assert.Contains(_server.Requests, r => r.Path == "/v1/embeddings");
        Assert.Contains(_server.Requests, r => r.Path == "/v1/chat/completions");
    }

    [Fact]
    public async Task Check_fails_when_the_configured_dimensions_do_not_match_the_model()
    {
        WriteEnv(dimensions: 768);   // the server returns 2048
        Assert.False(await Runner().CheckAsync(new Overrides(), inMemoryStore: true, default));
    }

    [Fact]
    public async Task Check_skips_chat_when_no_chat_key_is_set()
    {
        WriteEnv(dimensions: 2048, chatKey: "");
        Assert.True(await Runner().CheckAsync(new Overrides(), inMemoryStore: true, default));
        Assert.DoesNotContain(_server.Requests, r => r.Path == "/v1/chat/completions");
    }

    [Fact]
    public async Task The_in_memory_store_cannot_be_combined_with_no_ingest() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner().RunAsync(Set(), RunOptions.Parse(["--store", "memory", "--no-ingest"]), new Overrides(), default));

    /// <summary>
    /// The strongest privacy check available: through the real SDK and real HTTP, personal data in a question must not
    /// appear in ANY request body that reaches the provider (embedding or chat).
    /// </summary>
    [Fact]
    public async Task Personal_data_in_a_question_never_appears_in_any_http_request_body()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Chat:Endpoint"] = _server.BaseUrl, ["Chat:ApiKey"] = "k", ["Chat:Model"] = "fake-chat",
            ["Embedding:Endpoint"] = _server.BaseUrl, ["Embedding:ApiKey"] = "k", ["Embedding:Model"] = "fake-embed", ["Embedding:Dimensions"] = "2048",
            ["Paths:DocumentsPath"] = Path.Combine(_root, "data", "documents"),
            ["Paths:AuditLogPath"] = Path.Combine(_root, "audit.jsonl"),
        }).Build();
        var services = new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.None))
            .AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices()
            .AddSingleton<IVectorStore, InMemoryVectorStore>().BuildServiceProvider();

        await services.GetRequiredService<IngestionService>().IngestAsync(default);
        var outcome = await services.GetRequiredService<AnswerService>().AskAsync(
            "How long is the carrier claim window? Reply to jane.doe@example.com or call +20 100 123 4567.", default);

        Assert.False(outcome.Result.Declined);
        var bodies = _server.Requests.Where(r => r.Body is not null).Select(r => r.Body!.Value.GetRawText()).ToList();
        Assert.NotEmpty(bodies);
        Assert.All(bodies, b =>
        {
            Assert.DoesNotContain("jane.doe", b);
            Assert.DoesNotContain("123 4567", b);
        });
        Assert.Contains(bodies, b => b.Contains("[EMAIL_1]"));      // and the placeholder is what was sent instead

        var audit = JsonDocument.Parse((await File.ReadAllLinesAsync(Path.Combine(_root, "audit.jsonl"))).Single());
        Assert.DoesNotContain("jane.doe", audit.RootElement.GetRawText());
        Assert.Equal(outcome.RequestId, audit.RootElement.GetProperty("requestId").GetString());
    }
}
