using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Data;
using WarehouseAssistant.Infrastructure.Privacy;
using WarehouseAssistant.Infrastructure.Tools;

namespace WarehouseAssistant.Tests;

/// <summary>The agent as the API composes it: configuration in, working service out (or, deliberately, nothing).</summary>
public sealed class AgentCompositionTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;
    private readonly string _dir = Directory.CreateTempSubdirectory("agent-di").FullName;

    public async Task InitializeAsync() => _server = await FakeOpenAiServer.StartAsync();
    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    private ServiceProvider Build(Dictionary<string, string?> extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["Chat:Endpoint"] = _server.BaseUrl, ["Chat:ApiKey"] = "k", ["Chat:Model"] = "phase1-model",
            ["Embedding:Endpoint"] = _server.BaseUrl, ["Embedding:ApiKey"] = "k", ["Embedding:Model"] = "fake-embed", ["Embedding:Dimensions"] = "2048",
            ["Paths:DocumentsPath"] = _dir, ["Paths:AuditLogPath"] = Path.Combine(_dir, "audit.jsonl"),
        };
        foreach (var (k, v) in extra) values[k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.None))
            .AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices().AddWarehouseAgent(config).BuildServiceProvider();
    }

    private static Dictionary<string, string?> WithDatabase() => new() { ["ConnectionStrings:Warehouse"] = "Server=tcp:127.0.0.1,1;Database=KestrelBayWms;Connect Timeout=1" };

    [Fact]
    public void Without_a_warehouse_connection_string_the_agent_is_not_registered_and_phase_1_is_untouched()
    {
        using var sp = Build([]);

        Assert.Null(sp.GetService<AgentService>());
        Assert.NotNull(sp.GetService<AnswerService>());     // the document-only /ask path still works
    }

    [Fact]
    public void With_a_connection_string_the_agent_is_registered()
    {
        using var sp = Build(WithDatabase());
        Assert.NotNull(sp.GetService<AgentService>());
    }

    [Fact]
    public async Task The_agent_offers_the_model_the_eight_data_tools_plus_the_policy_search()
    {
        using var sp = Build(WithDatabase());
        _server.ThenSay("I can help with warehouse questions.");

        await sp.GetRequiredService<AgentService>().AskAsync("hello", default);

        var body = _server.Requests.Single(r => r.Path == "/v1/chat/completions").Body!.Value;
        var names = body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()!).Order().ToArray();
        Assert.Equal(
            ["find_items", "find_orders", "find_returns", "get_inbound_shipments", "get_order_status", "get_return_status", "get_stock_level", "get_suppliers", "search_policies"],
            names);
    }

    [Fact]
    public async Task The_agent_uses_its_own_model_when_one_is_configured_and_the_chat_model_otherwise()
    {
        using (var sp = Build(WithDatabase()))
        {
            _server.ThenSay("a");
            await sp.GetRequiredService<AgentService>().AskAsync("hello", default);
        }
        using (var sp = Build(WithDatabase().Concat(new Dictionary<string, string?> { ["Agent:Model"] = "gemma-4-26b-a4b-it" }).ToDictionary(k => k.Key, k => k.Value)))
        {
            _server.ThenSay("b");
            await sp.GetRequiredService<AgentService>().AskAsync("hello", default);
        }

        var models = _server.Requests.Where(r => r.Path == "/v1/chat/completions").Select(r => r.Body!.Value.GetProperty("model").GetString()).ToList();
        Assert.Equal(["phase1-model", "gemma-4-26b-a4b-it"], models);
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_fails_the_request_instead_of_letting_the_model_guess()
    {
        using var sp = Build(WithDatabase());   // the connection string points at nothing
        _server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("About 100 units, I think.");

        await Assert.ThrowsAsync<AgentToolFailureException>(() => sp.GetRequiredService<AgentService>().AskAsync("How many SKU-1042?", default));

        Assert.Equal(1, _server.ChatRequests);   // and the model was not asked to explain the outage away
    }

    [Fact]
    public void Invalid_agent_settings_are_rejected_at_startup_not_on_the_first_request()
    {
        var bad = new Dictionary<string, string?> { ["Agent:MaxSteps"] = "0" };
        using var sp = Build(bad);
        Assert.ThrowsAny<Exception>(() => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<WarehouseAssistant.Application.Options.AgentOptions>>().Value);
    }
}

/// <summary>The whole loop against the real seeded SQL Server database, with only the model scripted.</summary>
public sealed class AgentWithRealDatabaseTests(SeededDatabase db, AgentHarness h) : IClassFixture<SeededDatabase>, IClassFixture<AgentHarness>
{
    private IReadOnlyList<AITool> RealTools() => new WarehouseTools(db.Connection).CreateTools().Cast<AITool>().ToList();

    [SqlServerFact]
    public async Task A_stock_question_is_answered_from_what_SQL_Server_actually_returns()
    {
        h.Server.Reset();
        h.Audit.Records.Clear();
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" })).ThenSay("115 units are available and 12 are quarantined.");

        var o = await h.Agent(RealTools()).AskAsync("How many units of SKU-1042 are left?", default);

        Assert.Equal("data", o.Route);
        // The tool result the model was handed on the second step came from the real database, and holds the anchor figures.
        var toolMessage = h.ChatBodies()[1].GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool");
        var content = toolMessage.GetProperty("content").GetString()!;
        var data = JsonDocument.Parse(content).RootElement;
        Assert.Equal(115, data.GetProperty("availableToPromise").GetInt32());
        Assert.Equal(12, data.GetProperty("unitsQuarantined").GetInt32());
        Assert.Equal(137, data.GetProperty("unitsOnHand").GetInt32());
    }

    [SqlServerFact]
    public async Task A_question_that_needs_two_tools_runs_them_in_order_against_the_database()
    {
        h.Server.Reset();
        h.Audit.Records.Clear();
        h.Server.ThenCall(AgentHarness.Call("find_items", new { search = "storage bin" }))
            .ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }))
            .ThenSay("115 available.");

        var o = await h.Agent(RealTools()).AskAsync("How much storage bin stock?", default);

        Assert.Equal(["find_items", "get_stock_level"], o.ToolCalls.Select(t => t.Name).ToArray());
        Assert.All(o.ToolCalls, t => Assert.True(t.Ok));
        Assert.Equal(3, o.ModelCalls);
    }

    [SqlServerFact]
    public async Task A_bad_argument_from_the_model_comes_back_as_a_readable_error_and_the_loop_recovers()
    {
        h.Server.Reset();
        h.Audit.Records.Clear();
        h.Server.ThenCall(AgentHarness.Call("get_stock_level", new { sku = "1042; DROP TABLE wms.Items" }))
            .ThenCall(AgentHarness.Call("get_stock_level", new { sku = "SKU-1042" }))
            .ThenSay("115 available.");

        var o = await h.Agent(RealTools()).AskAsync("stock please", default);

        var firstResult = h.ChatBodies()[1].GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Contains("\"error\"", firstResult);                     // the model was told what was wrong
        Assert.Equal("115 available.", o.Answer);
    }

    /// <summary>
    /// If redaction mangled genuine data (an order number read as a phone number, a timestamp as an IP...), answers would be silently wrong.
    /// Every tool's real output must pass through the redactor untouched.
    /// </summary>
    [SqlServerFact]
    public async Task Genuine_tool_output_contains_nothing_the_redactor_would_change()
    {
        var tools = new WarehouseTools(db.Connection);
        var redactor = new RegexPiiRedactor();
        var outputs = new List<(string Tool, object Result)>
        {
            ("get_stock_level", await tools.GetStockLevelAsync("SKU-1042")),
            ("get_stock_level hazmat", await tools.GetStockLevelAsync("SKU-1031")),
            ("find_items", await tools.FindItemsAsync("a", 25)),
            ("get_order_status", await tools.GetOrderStatusAsync("ORD-100245")),
            ("get_order_status short", await tools.GetOrderStatusAsync("ORD-100250")),
            ("find_orders", await tools.FindOrdersAsync(null, null, 25)),
            ("get_inbound_shipments", await tools.GetInboundShipmentsAsync(null, null, null, 25)),
            ("get_return_status", await tools.GetReturnStatusAsync("RMA-7005")),
            ("find_returns", await tools.FindReturnsAsync(null, null, null, 25)),
            ("get_suppliers", await tools.GetSuppliersAsync(null, null, 25)),
        };

        foreach (var (tool, result) in outputs)
        {
            var json = JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions);
            var redacted = redactor.Redact(json);
            Assert.True(redacted.Total == 0, $"{tool}: the redactor changed real data ({string.Join(", ", redacted.Counts)}): {json[..Math.Min(200, json.Length)]}");
        }
    }
}
