using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace WarehouseAssistant.Tests;

/// <summary>
/// The single entry point, end to end: the real API with its real dependency-injection setup, a fake OpenAI-style server
/// standing in for the model, the in-memory vector store, and (when asked) a SQL connection string that points at nothing.
/// </summary>
public sealed class QueryEndpointTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;
    private readonly string _dir = Directory.CreateTempSubdirectory("query-e2e").FullName;
    private const string UnreachableSql = "Server=tcp:127.0.0.1,1;Database=KestrelBayWms;Connect Timeout=1";

    public async Task InitializeAsync()
    {
        _server = await FakeOpenAiServer.StartAsync();
        Directory.CreateDirectory(Path.Combine(_dir, "docs"));
        File.WriteAllText(Path.Combine(_dir, "docs", "damaged.md"),
            "# Damaged Goods\n\n## Quarantine rules\n\nDamaged goods may stay in the quarantine cage for a maximum of 14 days.\n");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    private WebApplicationFactory<Program> App(bool withDatabase, bool? exposeDirect = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Chat:Endpoint", _server.BaseUrl);
            b.UseSetting("Chat:ApiKey", "k");
            b.UseSetting("Chat:Model", "documents-model");
            b.UseSetting("Embedding:Endpoint", _server.BaseUrl);
            b.UseSetting("Embedding:ApiKey", "k");
            b.UseSetting("Embedding:Model", "fake-embed");
            b.UseSetting("Embedding:Dimensions", "2048");
            b.UseSetting("Embedding:MaxInputsPerMinute", "0");
            b.UseSetting("Embedding:ForbiddenRetries", "0");
            b.UseSetting("Agent:Model", "agent-model");
            b.UseSetting("Agent:RateLimitRetries", "0");
            b.UseSetting("VectorStore:Provider", "memory");
            b.UseSetting("Paths:DocumentsPath", Path.Combine(_dir, "docs"));
            b.UseSetting("Paths:AuditLogPath", Path.Combine(_dir, "audit.jsonl"));
            if (withDatabase) b.UseSetting("ConnectionStrings:Warehouse", UnreachableSql);
            if (exposeDirect is { } expose) b.UseSetting("Api:ExposeDirectEndpoints", expose ? "true" : "false");
            b.UseSetting("Logging:LogLevel:Default", "None");
        });
    }

    private static Task<HttpResponseMessage> Query(HttpClient c, string question) => c.PostAsJsonAsync("/query", new { question });

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private int ChatRequests(string model) =>
        _server.Requests.Count(r => r.Path == "/v1/chat/completions" && r.Body!.Value.GetProperty("model").GetString() == model);

    // ---- no live data configured: the document path ----

    [Fact]
    public async Task Without_a_warehouse_connection_the_question_goes_to_the_document_pipeline()
    {
        await using var app = App(withDatabase: false);
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/ingest", null)).StatusCode);
        _server.ThenSay("Damaged goods may stay in quarantine for 14 days [1].");

        var response = await Query(client, "How long can damaged goods stay in quarantine?");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("documents", body.GetProperty("handler").GetString());
        Assert.Equal("documents", body.GetProperty("route").GetString());
        Assert.False(body.GetProperty("declined").GetBoolean());
        Assert.True(body.GetProperty("sourced").GetBoolean());
        var citation = Assert.Single(body.GetProperty("citations").EnumerateArray());
        Assert.Equal("1", citation.GetProperty("ref").GetString());
        Assert.Equal("damaged.md", citation.GetProperty("document").GetString());
        Assert.Empty(body.GetProperty("toolCalls").EnumerateArray());
        Assert.Equal(1, ChatRequests("documents-model"));
        Assert.Equal(0, ChatRequests("agent-model"));   // the agent was never involved
    }

    [Fact]
    public async Task A_document_question_the_policies_do_not_cover_is_reported_as_declined()
    {
        await using var app = App(withDatabase: false);
        using var client = app.CreateClient();
        await client.PostAsync("/ingest", null);
        _server.ThenSay("NOT_COVERED");

        var body = await Json(await Query(client, "What is the dress code?"));

        Assert.Equal("documents", body.GetProperty("handler").GetString());
        Assert.True(body.GetProperty("declined").GetBoolean());
        Assert.False(body.GetProperty("sourced").GetBoolean());
        Assert.Empty(body.GetProperty("citations").EnumerateArray());
    }

    // ---- live data configured: the agent ----

    [Fact]
    public async Task With_a_warehouse_connection_every_question_goes_to_the_agent_not_the_document_pipeline()
    {
        await using var app = App(withDatabase: true);
        using var client = app.CreateClient();
        _server.ThenSay("I can help with warehouse questions.");

        var response = await Query(client, "hello");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("agent", body.GetProperty("handler").GetString());
        Assert.Equal("none", body.GetProperty("route").GetString());     // no tool produced a result
        Assert.True(body.GetProperty("declined").GetBoolean());
        Assert.False(body.GetProperty("sourced").GetBoolean());
        Assert.Equal(1, ChatRequests("agent-model"));
        Assert.Equal(0, ChatRequests("documents-model"));
    }

    [Fact]
    public async Task The_agent_can_answer_a_policy_question_and_its_citations_use_the_P_markers()
    {
        await using var app = App(withDatabase: true);
        using var client = app.CreateClient();
        await client.PostAsync("/ingest", null);
        _server.ThenCall(AgentHarness.Call("search_policies", new { question = "how long in quarantine" }))
               .ThenSay("Damaged goods may stay for 14 days [P1].");

        var body = await Json(await Query(client, "How long can damaged goods stay in quarantine?"));

        Assert.Equal("agent", body.GetProperty("handler").GetString());
        Assert.Equal("documents", body.GetProperty("route").GetString());
        Assert.True(body.GetProperty("sourced").GetBoolean());
        Assert.False(body.GetProperty("declined").GetBoolean());
        Assert.Equal("P1", Assert.Single(body.GetProperty("citations").EnumerateArray()).GetProperty("ref").GetString());
        Assert.Equal("search_policies", Assert.Single(body.GetProperty("toolCalls").EnumerateArray()).GetProperty("name").GetString());
    }

    /// <summary>
    /// The important property of the router: when a data source is down the request FAILS. It must not fall back to the
    /// document pipeline, which would answer a stock question from the policies and hide the outage.
    /// </summary>
    [Fact]
    public async Task When_the_database_is_down_the_request_fails_and_does_not_fall_back_to_the_documents()
    {
        await using var app = App(withDatabase: true);
        using var client = app.CreateClient();
        await client.PostAsync("/ingest", null);
        var embeddingsBefore = _server.Requests.Count(r => r.Path == "/v1/embeddings");
        _server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("About 100 units.");

        var response = await Query(client, "How many units of SKU-1042 are left?");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("100 units", await response.Content.ReadAsStringAsync());   // the model's guess never reaches the caller
        Assert.Equal(1, ChatRequests("agent-model"));                                       // nothing was asked after the failure
        Assert.Equal(0, ChatRequests("documents-model"));                                   // and no fallback to the document pipeline
        Assert.Equal(embeddingsBefore, _server.Requests.Count(r => r.Path == "/v1/embeddings"));   // not even a retrieval
    }

    // ---- input validation and the other endpoints ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_or_oversized_question_is_rejected_by_both_handlers(bool withDatabase)
    {
        await using var app = App(withDatabase);
        using var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await Query(client, "")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Query(client, "   ")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Query(client, new string('x', 1001))).StatusCode);
        Assert.Empty(_server.Requests.Where(r => r.Path == "/v1/chat/completions"));   // rejected before any model call
    }

    [Fact]
    public async Task The_older_endpoints_still_work_and_are_unchanged()
    {
        await using var noDb = App(withDatabase: false);
        using var c1 = noDb.CreateClient();
        await c1.PostAsync("/ingest", null);
        _server.ThenSay("14 days [1].");
        var ask = await c1.PostAsJsonAsync("/ask", new { question = "How long in quarantine?" });
        Assert.Equal(HttpStatusCode.OK, ask.StatusCode);
        Assert.False((await Json(ask)).TryGetProperty("handler", out _));   // the old response shape is untouched
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c1.PostAsJsonAsync("/agent/ask", new { question = "hi" })).StatusCode);

        await using var withDb = App(withDatabase: true);
        using var c2 = withDb.CreateClient();
        _server.ThenSay("hello");
        Assert.Equal(HttpStatusCode.OK, (await c2.PostAsJsonAsync("/agent/ask", new { question = "hi" })).StatusCode);
    }


    // ---- the switch that leaves /query as the only way to ask ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_the_direct_endpoints_switched_off_only_query_answers(bool withDatabase)
    {
        await using var app = App(withDatabase, exposeDirect: false);
        using var client = app.CreateClient();
        await client.PostAsync("/ingest", null);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/ask", new { question = "hi" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/agent/ask", new { question = "hi" })).StatusCode);
        Assert.Empty(_server.Requests.Where(r => r.Path == "/v1/chat/completions"));   // the removed endpoints never reached a model

        _server.ThenSay(withDatabase ? "hello" : "14 days [1].");
        var response = await Query(client, "How long can damaged goods stay in quarantine?");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(withDatabase ? "agent" : "documents", (await Json(response)).GetProperty("handler").GetString());
    }

    [Fact]
    public async Task Switching_the_direct_endpoints_off_leaves_ingest_and_the_health_checks_alone()
    {
        await using var app = App(withDatabase: false, exposeDirect: false);
        using var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/ingest", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task The_direct_endpoints_are_on_by_default_so_nothing_changes_unless_the_switch_is_set()
    {
        await using var app = App(withDatabase: false);   // the setting is not supplied: appsettings.json decides
        using var client = app.CreateClient();
        await client.PostAsync("/ingest", null);
        _server.ThenSay("14 days [1].");

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/ask", new { question = "How long in quarantine?" })).StatusCode);
    }
    [Fact]
    public async Task The_health_endpoint_does_not_depend_on_which_handler_is_selected()
    {
        await using var app = App(withDatabase: true);
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }
}
