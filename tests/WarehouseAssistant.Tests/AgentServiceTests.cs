using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Infrastructure.Privacy;
using WarehouseAssistant.Infrastructure.Resilience;
using OpenAI;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

/// <summary>
/// The agent over its real stack: the real OpenAI SDK, redaction, rate-limit retry and function-calling loop, talking HTTP to a
/// scripted fake server. Only the model's decisions are faked, which is exactly the part that cannot be unit-tested.
/// </summary>
public sealed class AgentHarness : IAsyncLifetime
{
    public FakeOpenAiServer Server { get; private set; } = null!;
    public InMemoryAuditLog Audit { get; } = new();
    private readonly string _docs = Directory.CreateTempSubdirectory("agent-docs").FullName;
    private RetrievalService _retrieval = null!;

    public async Task InitializeAsync()
    {
        Server = await FakeOpenAiServer.StartAsync();
        File.WriteAllText(Path.Combine(_docs, "damage.md"),
            "# Damaged Goods\n\n## Quarantine\n\nDamaged stock stays in cage Q-1 for fourteen days maximum before disposition.\n\n" +
            "## Claims\n\nCarrier claim notice for visible damage within forty eight hours of delivery.\n");
        var store = new FakeVectorStore();
        var embedder = new KeywordEmbedder();
        var embedding = Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions });
        await new IngestionService(store, embedder, Opts.Create(new RagOptions()), embedding,
            Opts.Create(new PathsOptions { DocumentsPath = _docs }), NullLogger<IngestionService>.Instance).IngestAsync(default);
        _retrieval = new RetrievalService(store, embedder, Opts.Create(new RagOptions { TopK = 3 }), embedding);
    }

    public async Task DisposeAsync()
    {
        await Server.DisposeAsync();
        Directory.Delete(_docs, true);
    }

    /// <summary>Data tools standing in for the SQL ones: same shape, no database.</summary>
    public static IReadOnlyList<AITool> DefaultTools() =>
    [
        AIFunctionFactory.Create((string sku) => new { found = true, sku, availableToPromise = 115, unitsQuarantined = 12 }, "get_stock_level", "Stock for one SKU."),
        AIFunctionFactory.Create((string? status) => new { count = 1, orders = new[] { new { orderNumber = "ORD-100250", status = status ?? "Short" } } }, "find_orders", "List orders."),
    ];

    public AgentService Agent(IReadOnlyList<AITool>? tools = null, int maxSteps = 6, int retries = 3, int timeoutSeconds = 30)
    {
        var real = new OpenAIClient(new ApiKeyCredential("k"),
            new OpenAIClientOptions { Endpoint = new Uri(Server.BaseUrl), RetryPolicy = new ClientRetryPolicy(0) })
            .GetChatClient("fake-agent").AsIChatClient();
        var redactor = new RegexPiiRedactor();
        var chat = new AgentChatClient(new RateLimitRetryChatClient(new RedactingChatClient(real, redactor), retries,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(2)));

        return new AgentService(chat, new AgentDataTools(tools ?? DefaultTools()), _retrieval, redactor, Audit,
            Opts.Create(new AgentOptions { MaxSteps = maxSteps, TimeoutSeconds = timeoutSeconds, MaxOutputTokens = 500 }),
            Opts.Create(new ChatModelOptions { Temperature = 0f }), NullLogger<AgentService>.Instance);
    }

    public static FakeOpenAiServer.ScriptedToolCall Call(string name, object arguments) => new(name, JsonSerializer.Serialize(arguments));

    /// <summary>The JSON bodies of the chat requests the server received, in order.</summary>
    public List<JsonElement> ChatBodies() =>
        Server.Requests.Where(r => r.Path == "/v1/chat/completions" && r.Body is not null).Select(r => r.Body!.Value).ToList();
}

public class AgentServiceTests(AgentHarness h) : IClassFixture<AgentHarness>
{
    // The fixture is shared by every test in this class, so each test starts by clearing what the previous one left behind.
    private AgentService Fresh(IReadOnlyList<AITool>? tools = null, int maxSteps = 6, int retries = 3)
    {
        h.Server.Reset();
        h.Audit.Records.Clear();
        return h.Agent(tools, maxSteps, retries);
    }

    // ---- routing and answers -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_data_question_runs_the_tool_and_answers_from_its_result()
    {
        var agent = Fresh();
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("There are 115 units available.");

        var o = await agent.AskAsync("How many units of SKU-1042 are left?", default);

        Assert.Equal("data", o.Route);
        Assert.True(o.Sourced);
        Assert.Equal("There are 115 units available.", o.Answer);
        var call = Assert.Single(o.ToolCalls);
        Assert.Equal("get_stock_level", call.Name);
        Assert.True(call.Ok);
        Assert.Contains("SKU-1042", call.ArgumentsJson);
        Assert.Equal(2, o.ModelCalls);             // one to choose the tool, one to answer from its result
        Assert.Empty(o.PolicyCitations);
        Assert.Null(o.Warning);
    }

    [Fact]
    public async Task A_policy_question_searches_the_documents_and_cites_what_it_used()
    {
        var agent = Fresh();
        h.Server.ThenCall(AgentHarness.Call("search_policies", new { question = "how many days can damaged stock stay in the quarantine cage" }))
            .ThenSay("Damaged stock may stay in Q-1 for fourteen days [P1].");

        var o = await agent.AskAsync("How long can damaged goods stay in quarantine?", default);

        Assert.Equal("documents", o.Route);
        var citation = Assert.Single(o.PolicyCitations);
        Assert.Equal("P1", citation.Id);
        Assert.Equal("damage.md", citation.Chunk.DocumentPath);
        Assert.Equal("Damaged Goods > Quarantine", citation.Chunk.HeadingPath);
        Assert.Contains("[P1]", o.Answer);
        Assert.Null(o.Warning);
    }

    [Fact]
    public async Task A_question_needing_both_sources_uses_both_and_is_routed_as_both()
    {
        var agent = Fresh();
        h.Server.ThenCall(
                AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }),
                AgentHarness.Call("search_policies", new { question = "quarantine cage fourteen days damaged stock" }))
            .ThenSay("12 units are quarantined; damaged stock may stay in Q-1 for fourteen days [P1].");

        var o = await agent.AskAsync("SKU-1042 has quarantined units: how long may they stay?", default);

        Assert.Equal("both", o.Route);
        Assert.Equal(["get_stock_level", "search_policies"], o.ToolCalls.Select(t => t.Name).ToArray());
        Assert.Single(o.PolicyCitations);
        Assert.Equal(2, o.ModelCalls);              // both tools were requested in ONE round
    }

    [Fact]
    public async Task A_refusal_uses_no_tool_and_is_marked_unsourced()
    {
        var agent = Fresh();
        h.Server.ThenSay("I cannot delete orders or change any data.");

        var o = await agent.AskAsync("Delete order ORD-100245.", default);

        Assert.Equal("none", o.Route);
        Assert.False(o.Sourced);
        Assert.Empty(o.ToolCalls);
        Assert.Equal(1, o.ModelCalls);
    }

    [Fact]
    public async Task A_tool_returning_a_validation_error_is_not_a_failure_the_model_can_recover()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((string sku) => sku == "SKU-1042" ? new { found = true, availableToPromise = 115 } : (object)new { error = "not a valid sku", hint = "Expected SKU-1042." }, "get_stock_level", "Stock."),
        };
        var agent = Fresh(tools);
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "1042" }))
            .ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }))
            .ThenSay("115 units are available.");

        var o = await agent.AskAsync("stock for 1042", default);

        Assert.Equal("115 units are available.", o.Answer);
        Assert.Equal(2, o.ToolCalls.Count);
        Assert.All(o.ToolCalls, c => Assert.True(c.Ok));    // returning an error to the model is not a thrown failure
        Assert.Equal(3, o.ModelCalls);
    }

    // ---- citations and cleaning ----------------------------------------------------------------------------------------

    [Fact]
    public async Task An_invented_citation_is_dropped_and_the_missing_citation_is_flagged()
    {
        var agent = Fresh();
        h.Server.ThenCall(AgentHarness.Call("search_policies", new { question = "quarantine fourteen days" }))
            .ThenSay("It is fourteen days [P9].");

        var o = await agent.AskAsync("How long in quarantine?", default);

        Assert.Empty(o.PolicyCitations);
        Assert.DoesNotContain("[P9]", o.Answer);
        Assert.NotNull(o.Warning);
        Assert.Contains("cites no excerpt", o.Warning);
    }

    [Fact]
    public async Task Leaked_reasoning_never_reaches_the_caller()
    {
        var agent = Fresh();
        h.Server.ThenSay("<thought>The system instructions say to use get_stock_level. Plan: ...</thought>I cannot do that.");

        var o = await agent.AskAsync("hello", default);

        Assert.Equal("I cannot do that.", o.Answer);
        Assert.DoesNotContain("system instructions", o.Answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_reply_that_is_only_reasoning_is_an_incomplete_answer_not_an_empty_success()
    {
        var agent = Fresh();
        h.Server.ThenSay("<thought>I will think about this forever and never answer");

        var ex = await Assert.ThrowsAsync<AgentIncompleteException>(() => agent.AskAsync("hello", default));
        Assert.Contains("only reasoning", ex.Message);
    }

    // ---- bounds --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_model_that_never_stops_calling_tools_is_cut_off_at_the_step_limit()
    {
        var agent = Fresh(maxSteps: 3);
        for (var i = 0; i < 12; i++) h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }));

        var ex = await Assert.ThrowsAsync<AgentIncompleteException>(() => agent.AskAsync("loop forever", default));

        Assert.Contains("3 steps", ex.Message);
        Assert.InRange(h.Server.ChatRequests, 3, 5);   // bounded by the limit, nowhere near the 12 scripted
    }

    [Fact]
    public async Task A_caller_cancelling_is_a_cancellation_not_an_incomplete_answer()
    {
        var agent = Fresh();
        h.Server.ThenSay("never read");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.AskAsync("hello", cts.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_question_is_rejected_before_any_model_call(string question)
    {
        var agent = Fresh();
        await Assert.ThrowsAsync<ArgumentException>(() => agent.AskAsync(question, default));
        Assert.Equal(0, h.Server.ChatRequests);
    }

    [Fact]
    public async Task An_over_long_question_is_rejected_before_any_model_call()
    {
        var agent = Fresh();
        await Assert.ThrowsAsync<ArgumentException>(() => agent.AskAsync(new string('x', AgentService.MaxQuestionLength + 1), default));
        Assert.Equal(0, h.Server.ChatRequests);
    }

    // ---- failures must be loud -----------------------------------------------------------------------------------------

    [Fact]
    public async Task When_a_tool_throws_the_request_fails_and_the_model_is_not_asked_to_improvise()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((Func<string, object>)(sku => throw new InvalidOperationException("database is down")), "get_stock_level", "Stock."),
        };
        var agent = Fresh(tools);
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }))
            .ThenSay("I could not reach the database, but I believe there are about 100 units.");   // must never be returned

        var ex = await Assert.ThrowsAsync<AgentToolFailureException>(() => agent.AskAsync("How many?", default));

        Assert.Equal("get_stock_level", ex.Tool);
        Assert.Equal(1, h.Server.ChatRequests);               // the loop stopped; no second model call on top of a failed tool
        var record = Assert.Single(h.Audit.Records);
        Assert.Equal(nameof(AgentToolFailureException), record.Error);
        Assert.False(Assert.Single(record.ToolCalls!).Ok);    // the failure is recorded
        Assert.Null(record.Answer);
    }

    [Fact]
    public async Task A_rate_limited_model_call_is_retried_and_the_question_still_gets_answered()
    {
        var agent = Fresh();
        h.Server.ThenFail(2, 429).ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("115 units.");

        var o = await agent.AskAsync("How many SKU-1042?", default);

        Assert.Equal("115 units.", o.Answer);
        Assert.Equal(4, h.Server.ChatRequests);               // 2 refused + the tool-call reply + the answer
    }

    [Fact]
    public async Task A_permanently_rate_limited_provider_surfaces_as_an_error_after_bounded_retries()
    {
        var agent = Fresh(retries: 2);
        h.Server.ThenFail(50, 429);

        await Assert.ThrowsAsync<ClientResultException>(() => agent.AskAsync("hello", default));
        Assert.Equal(3, h.Server.ChatRequests);               // the first attempt plus exactly 2 retries
    }

    // ---- what the provider is told and what the audit trail keeps ------------------------------------------------------

    [Fact]
    public async Task The_provider_is_given_the_pinned_system_prompt_and_every_tool_including_the_policy_search()
    {
        var agent = Fresh();
        h.Server.ThenSay("ok");

        await agent.AskAsync("hello", default);

        var body = Assert.Single(h.ChatBodies());
        var messages = body.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(AgentPrompt.System, messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        var names = body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Contains("search_policies", names);
        Assert.Contains("get_stock_level", names);
        Assert.Contains("find_orders", names);
    }

    [Fact]
    public async Task Personal_data_in_a_tool_result_never_reaches_the_provider_on_the_next_step_or_the_audit_file()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((string orderNumber) => new { orderNumber, buyerContact = "buyer.person@example.com", phone = "+20 100 123 4567", status = "Shipped" },
                "get_order_status", "Order."),
        };
        var agent = Fresh(tools);
        h.Server.ThenCall(AgentHarness.Call("get_order_status", new { orderNumber = "ORD-100245" })).ThenSay("It has shipped.");

        var o = await agent.AskAsync("Where is ORD-100245? My email is asker@example.org", default);

        // The second request carries the tool result. It must hold placeholders, not the personal data.
        var second = h.ChatBodies()[1].GetRawText();
        Assert.DoesNotContain("buyer.person@example.com", second);
        Assert.DoesNotContain("123 4567", second);
        Assert.Contains("[EMAIL_", second);
        Assert.DoesNotContain("asker@example.org", h.ChatBodies()[0].GetRawText());   // and the user's own email never left either

        var audit = JsonSerializer.Serialize(Assert.Single(h.Audit.Records));
        Assert.DoesNotContain("buyer.person@example.com", audit);
        Assert.DoesNotContain("asker@example.org", audit);
        Assert.DoesNotContain("123 4567", audit);
        Assert.Contains("[EMAIL_", Assert.Single(Assert.Single(h.Audit.Records).ToolCalls!).ResultPreview);
        Assert.Equal("data", o.Route);
    }

    [Fact]
    public async Task The_audit_record_lists_the_tool_calls_the_provider_calls_and_the_outcome()
    {
        var agent = Fresh();
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("115 units.");

        var o = await agent.AskAsync("How many?", default);

        var record = Assert.Single(h.Audit.Records);
        Assert.Equal(o.RequestId, record.RequestId);
        var tool = Assert.Single(record.ToolCalls!);
        Assert.Equal("get_stock_level", tool.Name);
        Assert.True(tool.Ok);
        Assert.True(tool.ResultChars > 0);
        Assert.Equal(2, record.ProviderCalls.Count(c => c.Kind == "chat"));
        Assert.Equal("115 units.", record.Answer);
        Assert.Null(record.Error);
        Assert.Contains(record.ProviderCalls.SelectMany(c => c.Sent), s => s.Contains("(tool call): get_stock_level"));
        Assert.Contains(record.ProviderCalls.SelectMany(c => c.Sent), s => s.Contains("(tool result):"));
    }
}

public class PolicySearchToolTests : IAsyncLifetime
{
    private readonly AgentHarness _h = new();
    public Task InitializeAsync() => _h.InitializeAsync();
    public Task DisposeAsync() => _h.DisposeAsync();

    private (PolicySearchTool Tool, AgentRequestContext Context) Make(double minScore = 0)
    {
        var context = new AgentRequestContext();
        var store = new FakeVectorStore();
        var embedder = new KeywordEmbedder();
        var dir = Directory.CreateTempSubdirectory("pst").FullName;
        File.WriteAllText(Path.Combine(dir, "damage.md"), "# Damaged Goods\n\n## Quarantine\n\nDamaged stock stays in cage Q-1 for fourteen days.\n\n## Claims\n\nCarrier claim notice within forty eight hours.\n");
        var emb = Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions });
        new IngestionService(store, embedder, Opts.Create(new RagOptions()), emb, Opts.Create(new PathsOptions { DocumentsPath = dir }),
            NullLogger<IngestionService>.Instance).IngestAsync(default).GetAwaiter().GetResult();
        var retrieval = new RetrievalService(store, embedder, Opts.Create(new RagOptions { TopK = 2, MinScore = minScore }), emb);
        return (new PolicySearchTool(retrieval, context), context);
    }

    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o, AIJsonUtilities.DefaultOptions);

    [Fact]
    public async Task Excerpts_get_request_wide_ids_in_rank_order_and_carry_their_source()
    {
        var (tool, context) = Make();

        var r = J(await tool.SearchPoliciesAsync("damaged stock quarantine cage fourteen days"));

        Assert.True(r.GetProperty("found").GetBoolean());
        var first = r.GetProperty("excerpts")[0];
        Assert.Equal("P1", first.GetProperty("id").GetString());
        Assert.Equal("damage.md", first.GetProperty("document").GetString());
        Assert.Equal("Damaged Goods > Quarantine", first.GetProperty("section").GetString());
        Assert.Contains("fourteen days", first.GetProperty("text").GetString());
        Assert.Equal(2, context.Excerpts.Count);
        Assert.Equal(["P1", "P2"], context.Excerpts.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task Searching_again_reuses_ids_for_the_same_chunk_and_continues_numbering_for_new_ones()
    {
        var (tool, context) = Make();

        await tool.SearchPoliciesAsync("damaged stock quarantine cage fourteen days");
        var again = J(await tool.SearchPoliciesAsync("damaged stock quarantine cage fourteen days"));

        Assert.Equal("P1", again.GetProperty("excerpts")[0].GetProperty("id").GetString());   // same chunk, same id
        Assert.Equal(2, context.Excerpts.Count);                                              // nothing duplicated
    }

    [Fact]
    public async Task Two_requests_never_share_ids_or_excerpts()
    {
        var (toolA, contextA) = Make();
        var (toolB, contextB) = Make();

        await toolA.SearchPoliciesAsync("damaged stock quarantine");
        Assert.Empty(contextB.Excerpts);
        await toolB.SearchPoliciesAsync("carrier claim notice");
        Assert.Equal(["P1", "P2"], contextB.Excerpts.Select(e => e.Id).ToArray());   // numbering starts afresh: A's searches did not advance B's counter
        Assert.Equal(["P1", "P2"], contextA.Excerpts.Select(e => e.Id).ToArray());
        Assert.NotSame(contextA, contextB);
    }

    [Fact]
    public async Task When_nothing_is_relevant_it_says_so_and_records_no_excerpt()
    {
        var (tool, context) = Make(minScore: 0.99);

        var r = J(await tool.SearchPoliciesAsync("zebra giraffe savannah"));

        Assert.False(r.GetProperty("found").GetBoolean());
        Assert.Empty(r.GetProperty("excerpts").EnumerateArray());
        Assert.Empty(context.Excerpts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_question_returns_a_readable_error(string question)
    {
        var (tool, _) = Make();
        var r = J(await tool.SearchPoliciesAsync(question));
        Assert.True(r.TryGetProperty("error", out _));
        Assert.True(r.TryGetProperty("hint", out _));
    }

    [Fact]
    public async Task An_over_long_or_control_character_question_is_rejected_without_searching()
    {
        var (tool, context) = Make();
        Assert.True(J(await tool.SearchPoliciesAsync(new string('a', 301))).TryGetProperty("error", out _));
        Assert.True(J(await tool.SearchPoliciesAsync("bad\u0007text")).TryGetProperty("error", out _));
        Assert.Empty(context.Excerpts);
    }

    [Fact]
    public void The_tool_is_offered_under_its_documented_name_with_a_useful_description()
    {
        var (tool, _) = Make();
        var fn = tool.CreateFunction();
        Assert.Equal("search_policies", fn.Name);
        Assert.Contains("do NOT use it for current numbers", fn.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[P1]", fn.Description);
    }
}

public class PolicyCitationsTests
{
    private static PolicyExcerpt E(string id) =>
        new(id, new WarehouseAssistant.Domain.Chunk(Guid.NewGuid(), "d.md", 0, "H", "t", "h"), 0.5f);

    private static readonly IReadOnlyList<PolicyExcerpt> Retrieved = [E("P1"), E("P2"), E("P3")];

    [Fact]
    public void Valid_markers_are_mapped_in_order_of_first_appearance_without_duplicates()
    {
        var p = PolicyCitations.Parse("A [P2]. B [P1][P2]. C [P3].", Retrieved);
        Assert.Equal(["P2", "P1", "P3"], p.Citations.Select(c => c.Id).ToArray());
        Assert.Equal("A [P2]. B [P1][P2]. C [P3].", p.Text);
    }

    [Fact]
    public void Comma_lists_and_lower_case_are_normalised()
    {
        var p = PolicyCitations.Parse("See [P1, P3] and [p2].", Retrieved);
        Assert.Equal("See [P1][P3] and [P2].", p.Text);
        Assert.Equal(3, p.Citations.Count);
    }

    [Theory]
    [InlineData("Made up [P9].", "Made up .")]
    [InlineData("Also made up [P0][P7].", "Also made up .")]
    public void Markers_that_were_never_retrieved_are_dropped(string input, string expected)
    {
        var p = PolicyCitations.Parse(input, Retrieved);
        Assert.Empty(p.Citations);
        Assert.Equal(expected, p.Text);
    }

    [Fact]
    public void A_mixed_marker_keeps_only_the_valid_ids()
    {
        var p = PolicyCitations.Parse("Fact [P1, P9].", Retrieved);
        Assert.Equal("Fact [P1].", p.Text);
        Assert.Single(p.Citations);
    }

    [Fact]
    public void Brackets_that_are_not_citations_are_left_alone()
    {
        var p = PolicyCitations.Parse("Use form [DMG-02] and [Q-1] and [1].", Retrieved);
        Assert.Equal("Use form [DMG-02] and [Q-1] and [1].", p.Text);
        Assert.Empty(p.Citations);
    }

    [Fact]
    public void With_nothing_retrieved_every_marker_is_invalid()
    {
        var p = PolicyCitations.Parse("Claim [P1].", []);
        Assert.Empty(p.Citations);
        Assert.DoesNotContain("[P1]", p.Text);
    }
}
