using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Audit;
using WarehouseAssistant.Infrastructure.Privacy;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

public class RedactingClientTests
{
    private static readonly RegexPiiRedactor Redactor = new();

    [Fact]
    public async Task Chat_messages_are_redacted_before_reaching_the_provider_and_callers_messages_are_untouched()
    {
        var inner = new FakeChatClient("ok");
        var client = new RedactingChatClient(inner, Redactor);
        var original = new List<ChatMessage>
        {
            new(ChatRole.System, "Be brief."),
            new(ChatRole.User, "Email jane@example.com or ring +20 100 123 4567"),
        };

        var response = await client.GetResponseAsync(original);

        Assert.Equal("ok", response.Text);
        Assert.Equal("Email [EMAIL_1] or ring [PHONE_1]", inner.LastMessages[1].Text);
        Assert.Equal("Be brief.", inner.LastMessages[0].Text);
        Assert.Equal("Email jane@example.com or ring +20 100 123 4567", original[1].Text);   // not mutated
        Assert.Equal(ChatRole.User, inner.LastMessages[1].Role);
    }

    [Fact]
    public async Task The_streaming_path_is_redacted_too()
    {
        var inner = new FakeChatClient("ok");
        var client = new RedactingChatClient(inner, Redactor);

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "mail jane@example.com")])) { }

        Assert.Equal(1, inner.StreamingCalls);
        Assert.Equal("mail [EMAIL_1]", inner.LastMessages[0].Text);
    }

    [Fact]
    public async Task Content_that_cannot_be_inspected_is_refused_not_forwarded()
    {
        var inner = new FakeChatClient("ok");
        var client = new RedactingChatClient(inner, Redactor);
        var message = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, "image/png")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync([message]));
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task Embedding_inputs_are_redacted_and_order_and_count_are_preserved()
    {
        var inner = new KeywordEmbedder();
        var generator = new RedactingEmbeddingGenerator(inner, Redactor);

        var result = await generator.GenerateAsync(["plain text", "mail jane@example.com", "third"]);

        Assert.Equal(3, result.Count);
        Assert.Equal(["plain text", "mail [EMAIL_1]", "third"], inner.Inputs);
    }

    [Fact]
    public async Task Provider_calls_are_recorded_only_inside_an_audit_scope()
    {
        var generator = new RedactingEmbeddingGenerator(new KeywordEmbedder(), Redactor);

        await generator.GenerateAsync(["outside jane@example.com"]);          // e.g. bulk ingestion: nothing to record into
        Assert.Null(AuditScope.Current);

        using (AuditScope.Begin(out var trail))
        {
            await generator.GenerateAsync(["inside jane@example.com"]);
            var call = Assert.Single(trail.Calls);
            Assert.Equal("embedding", call.Kind);
            Assert.Equal(["inside [EMAIL_1]"], call.Sent);
            Assert.Equal(1, call.Redactions["EMAIL"]);
        }
        Assert.Null(AuditScope.Current);
    }

    [Fact]
    public void The_only_registered_model_clients_are_the_redacting_decorators()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Chat:Endpoint"] = "https://api.example.com/v1", ["Chat:ApiKey"] = "k", ["Chat:Model"] = "m",
            ["Embedding:Endpoint"] = "http://localhost:11434/v1", ["Embedding:ApiKey"] = "k", ["Embedding:Model"] = "e", ["Embedding:Dimensions"] = "768",
        }).Build();
        var services = new ServiceCollection().AddLogging().AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices().BuildServiceProvider();

        Assert.IsType<RedactingChatClient>(services.GetRequiredService<IChatClient>());
        Assert.IsType<RedactingEmbeddingGenerator>(services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
    }
}

/// <summary>The headline guarantee: personal data in a question reaches neither provider nor the audit file.</summary>
public sealed class PrivacyEndToEndTests : IDisposable
{
    private const string Email = "jane.doe@example.com";
    private const string Phone = "+20 100 123 4567";
    private readonly string _dir = Directory.CreateTempSubdirectory("privacy-test").FullName;
    private readonly FakeVectorStore _store = new();
    private readonly KeywordEmbedder _embedder = new();
    private readonly FakeChatClient _chat = new("Notify the carrier within 48 hours [1].", new UsageDetails { InputTokenCount = 100, OutputTokenCount = 9 });
    private readonly InMemoryAuditLog _audit = new();

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<AnswerService> BuildAsync()
    {
        File.WriteAllText(Path.Combine(_dir, "damage.md"),
            "# Damaged Goods\n\n## Claims\n\nCarrier claim notice for visible damage within forty eight hours of delivery.\n");
        await new IngestionService(_store, _embedder, Opts.Create(new RagOptions()),
            Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions }),
            Opts.Create(new PathsOptions { DocumentsPath = _dir }), NullLogger<IngestionService>.Instance).IngestAsync(default);

        var redactor = new RegexPiiRedactor();
        var retrieval = new RetrievalService(_store, new RedactingEmbeddingGenerator(_embedder, redactor),
            Opts.Create(new RagOptions { TopK = 3 }),
            Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions }));
        return new AnswerService(retrieval, new RedactingChatClient(_chat, redactor), redactor, _audit,
            Opts.Create(new ChatModelOptions()), NullLogger<AnswerService>.Instance);
    }

    [Fact]
    public async Task Personal_data_in_a_question_never_reaches_the_embedder_the_model_or_the_audit_record()
    {
        var service = await BuildAsync();
        _embedder.Inputs.Clear();

        var outcome = await service.AskAsync($"What is the carrier claim notice for damage? Reply to {Email} or call {Phone}.", default);

        // Provider side. (NotEmpty first: Assert.All on an empty list would pass vacuously.)
        Assert.NotEmpty(_embedder.Inputs);
        Assert.All(_embedder.Inputs, i => { Assert.DoesNotContain("jane.doe", i); Assert.DoesNotContain("4567", i); });
        Assert.All(_chat.LastMessages, m => { Assert.DoesNotContain("jane.doe", m.Text); Assert.DoesNotContain("4567", m.Text); });
        Assert.Contains("[EMAIL_1]", _chat.LastMessages[1].Text);

        // Audit side.
        var record = Assert.Single(_audit.Records);
        Assert.Equal(outcome.RequestId, record.RequestId);
        Assert.Contains("[EMAIL_1]", record.Question);
        Assert.Equal(1, record.QuestionRedactions["EMAIL"]);
        Assert.Equal(1, record.QuestionRedactions["PHONE"]);
        Assert.Equal(["embedding", "chat"], record.ProviderCalls.Select(c => c.Kind));
        var serialized = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("jane.doe", serialized);
        Assert.DoesNotContain("4567", serialized);
    }

    [Fact]
    public async Task Audit_record_captures_what_was_retrieved_what_was_sent_and_the_outcome()
    {
        var service = await BuildAsync();

        var outcome = await service.AskAsync("What is the carrier claim notice for damage?", default);

        var record = Assert.Single(_audit.Records);
        var chunk = Assert.Single(record.Retrieved);
        Assert.Equal("damage.md", chunk.Document);
        Assert.Equal("Damaged Goods > Claims", chunk.Section);
        Assert.True(chunk.SentToModel);
        Assert.Contains("Question: What is the carrier claim notice for damage?", record.ProviderCalls.Single(c => c.Kind == "chat").Sent.Last());
        Assert.Equal(outcome.Result.Answer, record.Answer);
        Assert.False(record.Declined);
        Assert.Equal([chunk.ChunkId], record.CitedChunks);
        Assert.Equal(100, record.InputTokens);
        Assert.Null(record.Error);
    }

    [Fact]
    public async Task A_provider_failure_is_still_audited_with_what_was_already_sent()
    {
        var service = await BuildAsync();
        _chat.Throw = new HttpRequestException("provider down");

        await Assert.ThrowsAsync<HttpRequestException>(() => service.AskAsync($"claim notice for damage from {Email}", default));

        var record = Assert.Single(_audit.Records);
        Assert.Equal(nameof(HttpRequestException), record.Error);
        Assert.Null(record.Answer);
        Assert.Contains(record.ProviderCalls, c => c.Kind == "chat");     // recorded before the provider was invoked
        Assert.DoesNotContain("jane.doe", JsonSerializer.Serialize(record));
    }

    [Fact]
    public async Task A_failing_audit_write_does_not_fail_the_users_request()
    {
        var service = await BuildAsync();
        _audit.ThrowOnWrite = true;

        var outcome = await service.AskAsync("carrier claim notice for damage", default);

        Assert.False(outcome.Result.Declined);
        Assert.Empty(_audit.Records);
    }

    [Fact]
    public async Task Concurrent_requests_keep_their_own_provider_calls_separate()
    {
        var service = await BuildAsync();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => service.AskAsync($"carrier claim notice for damage number {i}", default)));

        Assert.Equal(10, _audit.Records.Count);
        Assert.All(_audit.Records, r =>
        {
            Assert.Equal(2, r.ProviderCalls.Count);
            var number = r.Question.Split(' ').Last();
            Assert.All(r.ProviderCalls, c => Assert.Contains(number, c.Sent.Last()));
        });
    }
}

public sealed class FileAuditLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audit-test").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static AuditRecord Record(string id, string? error = null) => new(
        id, DateTimeOffset.UtcNow, "question [EMAIL_1]", new Dictionary<string, int> { ["EMAIL"] = 1 },
        [new AuditChunk(Guid.NewGuid(), "a.md", "A > B", 0.5f, true)],
        [new ProviderCall("chat", ["user: hi"], new Dictionary<string, int>())],
        "answer", false, null, [], 10, 5, 123, error);

    [Fact]
    public async Task Appends_one_valid_json_line_per_record_creating_the_directory()
    {
        var path = Path.Combine(_dir, "nested", "audit.jsonl");
        using var log = new FileAuditLog(Opts.Create(new PathsOptions { AuditLogPath = path }));

        await log.WriteAsync(Record("r1"), default);
        await log.WriteAsync(Record("r2", error: "HttpRequestException"), default);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("r1", first.RootElement.GetProperty("requestId").GetString());
        Assert.False(first.RootElement.TryGetProperty("error", out _));          // nulls are omitted
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("HttpRequestException", second.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Concurrent_writes_never_interleave()
    {
        var path = Path.Combine(_dir, "audit.jsonl");
        using var log = new FileAuditLog(Opts.Create(new PathsOptions { AuditLogPath = path }));

        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => log.WriteAsync(Record($"r{i}"), default)));

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(60, lines.Length);
        var ids = lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("requestId").GetString()).ToHashSet();
        Assert.Equal(60, ids.Count);
    }
}
