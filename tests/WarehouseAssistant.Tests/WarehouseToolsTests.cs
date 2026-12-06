using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using WarehouseAssistant.Infrastructure.Data;
using WarehouseAssistant.Infrastructure.Tools;

namespace WarehouseAssistant.Tests;

public class ToolInputTests
{
    [Theory]
    [InlineData("SKU-1042", "SKU-1042")]
    [InlineData("  sku-1042  ", "SKU-1042")]
    [InlineData("Sku-100", "SKU-100")]
    public void Valid_skus_are_normalised(string input, string expected)
    {
        Assert.Equal(expected, ToolInput.Sku(input, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1042")]
    [InlineData("SKU-12")]
    [InlineData("SKU-1234567")]
    [InlineData("SKU-1042'; DROP TABLE wms.Items;--")]
    [InlineData("SKU-1042 OR 1=1")]
    [InlineData("SKU-10\n42")]
    [InlineData("../../etc/passwd")]
    [InlineData("SKU-１０４２")]   // full-width digits: look like digits to a human, are not [0-9]
    public void Anything_that_is_not_exactly_a_sku_is_rejected_with_a_hint(string? input)
    {
        Assert.Null(ToolInput.Sku(input, out var error));
        Assert.NotNull(error);
        Assert.Contains("SKU-1042", error!.Hint);
    }

    [Theory]
    [InlineData("ORD-100245", true)]
    [InlineData("ord-100245", true)]
    [InlineData("ORD-1", false)]
    [InlineData("ORD-100245; --", false)]
    [InlineData("100245", false)]
    public void Order_numbers_are_validated(string input, bool valid) =>
        Assert.Equal(valid, ToolInput.OrderNumber(input, out _) is not null);

    [Theory]
    [InlineData("RMA-7005", true)]
    [InlineData("rma-7005", true)]
    [InlineData("RMA-7005' OR '1'='1", false)]
    [InlineData("7005", false)]
    public void Rma_numbers_are_validated(string input, bool valid) =>
        Assert.Equal(valid, ToolInput.Rma(input, out _) is not null);

    [Theory]
    [InlineData("R4", "R4")]
    [InlineData("d12", "D12")]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    public void Optional_dock_doors_allow_blank_and_normalise(string? input, string? expected)
    {
        Assert.Equal(expected, ToolInput.DockDoor(input, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("SKU-１０４２")]        // full-width digits
    [InlineData("SKU-١٠٤٢")]           // Arabic-Indic digits
    [InlineData("ORD-１００２４５")]
    [InlineData("RMA-７００５")]
    [InlineData("R４")]
    public void Look_alike_unicode_digits_are_rejected_in_every_strict_code(string input)
    {
        Assert.Null(ToolInput.Sku(input, out _));
        Assert.Null(ToolInput.OrderNumber(input, out _));
        Assert.Null(ToolInput.Rma(input, out _));
        Assert.Null(ToolInput.DockDoor(input, out _));
    }

    [Theory]
    [InlineData("R99999")]
    [InlineData("Z4")]
    [InlineData("R4; DROP")]
    public void Bad_dock_doors_are_rejected(string input)
    {
        Assert.Null(ToolInput.DockDoor(input, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Enum_filters_match_case_insensitively_and_return_the_canonical_spelling()
    {
        Assert.Equal("OnPlan", ToolInput.OneOf("onplan", ToolInput.SupplierStatuses, "status", out var e1));
        Assert.Null(e1);
        Assert.Equal("DEFECT", ToolInput.OneOf(" defect ", ToolInput.ReturnReasons, "reasonCode", out _));
        Assert.Null(ToolInput.OneOf(null, ToolInput.OrderStatuses, "status", out var e2));   // blank = no filter, not an error
        Assert.Null(e2);
    }

    [Fact]
    public void An_unknown_enum_value_lists_the_valid_ones_so_the_model_can_correct_itself()
    {
        Assert.Null(ToolInput.OneOf("Teleported", ToolInput.OrderStatuses, "status", out var error));
        Assert.Contains("Picking", error!.Hint);
        Assert.Contains("Short", error.Hint);
    }

    [Fact]
    public void Echoed_bad_values_are_capped_and_stripped_of_control_characters()
    {
        var hostile = "SKU\u0000\u001b[31m" + new string('x', 500);
        ToolInput.Sku(hostile, out var error);

        Assert.True(error!.Error.Length < 200);
        // Not Assert.DoesNotContain(string, string): that compares culture-sensitively, where \u0000 is ignorable and "found" everywhere.
        Assert.False(error.Error.Any(char.IsControl), "control characters must not be echoed back to the model");
    }

    [Theory]
    [InlineData("storage bin", "%storage bin%")]
    [InlineData("100%", "%100\\%%")]
    [InlineData("a_b", "%a\\_b%")]
    [InlineData("[abc]", "%\\[abc]%")]
    [InlineData("back\\slash", "%back\\\\slash%")]
    public void Search_text_has_like_wildcards_neutralised_so_a_percent_cannot_match_everything(string input, string expected)
    {
        Assert.Equal(expected, ToolInput.SearchPattern(input, "search", required: true, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void Search_text_is_required_when_required_and_ignored_when_optional()
    {
        Assert.Null(ToolInput.SearchPattern("  ", "search", required: true, out var error));
        Assert.NotNull(error);
        Assert.Null(ToolInput.SearchPattern("  ", "customer", required: false, out var none));
        Assert.Null(none);
    }

    [Fact]
    public void Search_text_has_a_length_limit_and_refuses_control_characters()
    {
        Assert.Null(ToolInput.SearchPattern(new string('a', ToolInput.MaxTextLength + 1), "search", true, out var tooLong));
        Assert.NotNull(tooLong);
        Assert.Null(ToolInput.SearchPattern("bad\u0007text", "search", true, out var control));
        Assert.NotNull(control);
        Assert.NotNull(ToolInput.SearchPattern(new string('a', ToolInput.MaxTextLength), "search", true, out _));
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(7, 7)]
    [InlineData(25, 25)]
    [InlineData(26, 25)]
    [InlineData(int.MaxValue, 25)]
    public void Row_limits_are_clamped_whatever_the_model_asks_for(int? requested, int expected) =>
        Assert.Equal(expected, ToolInput.Max(requested));
}

public class WarehouseToolSchemaTests
{
    // A connection string that can never succeed: any test using it proves the code did NOT try to reach a database.
    private static readonly WarehouseTools Offline = new("Server=tcp:127.0.0.1,1;Database=KestrelBayWms;Connect Timeout=1");

    private static async Task<JsonElement> Call(AIFunction fn, params (string Key, object? Value)[] args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var (k, v) in args) arguments[k] = v;
        var result = await fn.InvokeAsync(arguments);
        return JsonSerializer.SerializeToElement(result, AIJsonUtilities.DefaultOptions);
    }

    [Fact]
    public void The_model_sees_eight_uniquely_named_snake_case_tools_each_with_a_real_description()
    {
        var tools = Offline.CreateTools();

        Assert.Equal(8, tools.Count);
        Assert.Equal(tools.Count, tools.Select(t => t.Name).Distinct().Count());
        Assert.All(tools, t =>
        {
            Assert.Matches("^[a-z]+(_[a-z]+)+$", t.Name);
            Assert.True(t.Description.Length > 100, $"{t.Name} description is too thin for a model to choose by");
        });
        Assert.Equal(
            ["find_items", "find_orders", "find_returns", "get_inbound_shipments", "get_order_status", "get_return_status", "get_stock_level", "get_suppliers"],
            tools.Select(t => t.Name).Order().ToArray());
    }

    [Fact]
    public void Required_arguments_are_declared_required_and_filters_are_optional()
    {
        var byName = Offline.CreateTools().ToDictionary(t => t.Name);

        string[] Required(string tool) => byName[tool].JsonSchema.TryGetProperty("required", out var r)
            ? r.EnumerateArray().Select(e => e.GetString()!).ToArray()
            : [];   // a schema with nothing required omits the property entirely

        Assert.Equal(["sku"], Required("get_stock_level"));
        Assert.Equal(["search"], Required("find_items"));
        Assert.Equal(["orderNumber"], Required("get_order_status"));
        Assert.Equal(["rma"], Required("get_return_status"));
        Assert.Empty(Required("find_orders"));
        Assert.Empty(Required("get_inbound_shipments"));
        Assert.Empty(Required("find_returns"));
        Assert.Empty(Required("get_suppliers"));
    }

    [Fact]
    public void Every_parameter_has_a_description_the_model_can_read_and_no_tool_accepts_free_form_sql()
    {
        foreach (var tool in Offline.CreateTools())
        {
            var props = tool.JsonSchema.GetProperty("properties");
            foreach (var p in props.EnumerateObject())
            {
                Assert.True(p.Value.TryGetProperty("description", out var d) && d.GetString()!.Length > 10, $"{tool.Name}.{p.Name} has no description");
                Assert.DoesNotContain("sql", p.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("query", p.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task Bad_arguments_return_a_readable_error_without_touching_the_database()
    {
        var byName = Offline.CreateTools().ToDictionary(t => t.Name);

        // The connection string is unreachable, so if any of these opened a connection they would throw instead of returning.
        var cases = new (string Tool, (string, object?)[] Args)[]
        {
            ("get_stock_level", [("sku", "SKU-1042'; DROP TABLE wms.Items;--")]),
            ("get_stock_level", [("sku", "")]),
            ("find_items", [("search", new string('x', 500))]),
            ("get_order_status", [("orderNumber", "not an order")]),
            ("find_orders", [("status", "Teleported")]),
            ("get_inbound_shipments", [("dockDoor", "Z99")]),
            ("get_inbound_shipments", [("status", "Nope")]),
            ("get_return_status", [("rma", "RMA-1; --")]),
            ("find_returns", [("grade", "Z")]),
            ("find_returns", [("reasonCode", "STOLEN")]),
            ("get_suppliers", [("status", "Great")]),
        };

        foreach (var (tool, args) in cases)
        {
            var result = await Call(byName[tool], args);
            Assert.True(result.TryGetProperty("error", out var error) && error.GetString()!.Length > 0, $"{tool} did not return an error");
            Assert.True(result.TryGetProperty("hint", out var hint) && hint.GetString()!.Length > 0, $"{tool} gave no hint");
        }
    }

    [Fact]
    public async Task A_database_outage_is_reported_not_hidden_so_the_model_cannot_improvise_an_answer()
    {
        var stock = Offline.CreateTools().First(t => t.Name == "get_stock_level");

        await Assert.ThrowsAnyAsync<SqlException>(() => Call(stock, ("sku", "SKU-1042")));
    }
}

/// <summary>One seeded database shared by the read-only tool tests (they never change it, and a test checks that).</summary>
public sealed class SeededDatabase : IAsyncLifetime
{
    private TempDb? _db;
    public string Connection => _db!.Connection;
    public string Name => _db!.Name;

    public async Task InitializeAsync()
    {
        if (!TestSql.Available) return;   // the tests are skipped in this case
        _db = new TempDb();
        await DemoDatabase.CreateAsync(_db.Connection);
    }

    public async Task DisposeAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}

public class WarehouseToolsDatabaseTests(SeededDatabase fixture) : IClassFixture<SeededDatabase>
{
    private AIFunction Tool(string name) => new WarehouseTools(fixture.Connection).CreateTools().First(t => t.Name == name);

    private async Task<JsonElement> Call(string tool, params (string Key, object? Value)[] args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var (k, v) in args) arguments[k] = v;
        var result = await Tool(tool).InvokeAsync(arguments);
        return JsonSerializer.SerializeToElement(result, AIJsonUtilities.DefaultOptions);
    }

    // ---- stock ---------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Stock_level_matches_the_anchor_values_and_separates_quarantined_from_available()
    {
        var r = await Call("get_stock_level", ("sku", "SKU-1042"));

        Assert.True(r.GetProperty("found").GetBoolean());
        Assert.Equal(DemoAnchors.StockTotalOnHand, r.GetProperty("unitsOnHand").GetInt32());
        Assert.Equal(DemoAnchors.StockQuarantined, r.GetProperty("unitsQuarantined").GetInt32());
        Assert.Equal(DemoAnchors.StockAllocated, r.GetProperty("unitsAllocated").GetInt32());
        Assert.Equal(DemoAnchors.StockAvailableToPromise, r.GetProperty("availableToPromise").GetInt32());
        Assert.Equal(3, r.GetProperty("locations").GetArrayLength());
        Assert.Equal("Heavy duty storage bin 60L", r.GetProperty("description").GetString());
    }

    [SqlServerFact]
    public async Task A_lower_case_sku_works_and_an_unknown_sku_is_found_false_not_an_error()
    {
        Assert.True((await Call("get_stock_level", ("sku", "sku-1042"))).GetProperty("found").GetBoolean());

        var missing = await Call("get_stock_level", ("sku", "SKU-9999"));
        Assert.False(missing.GetProperty("found").GetBoolean());
        Assert.Contains("SKU-9999", missing.GetProperty("message").GetString());
    }

    [SqlServerFact]
    public async Task Hazardous_and_chilled_flags_come_through()
    {
        var solvent = await Call("get_stock_level", ("sku", "SKU-1031"));
        Assert.True(solvent.GetProperty("isHazmat").GetBoolean());
        Assert.Equal("HZ-1", solvent.GetProperty("locations")[0].GetProperty("location").GetString());

        var yoghurt = await Call("get_stock_level", ("sku", "SKU-1038"));
        Assert.True(yoghurt.GetProperty("isChilled").GetBoolean());
    }

    [SqlServerFact]
    public async Task Find_items_searches_description_category_and_sku()
    {
        var byDescription = await Call("find_items", ("search", "storage bin"));
        Assert.Contains(byDescription.GetProperty("items").EnumerateArray(), i => i.GetProperty("sku").GetString() == "SKU-1042");

        var bySku = await Call("find_items", ("search", "sku-1042"));
        Assert.Equal("SKU-1042", bySku.GetProperty("items")[0].GetProperty("sku").GetString());

        var byCategory = await Call("find_items", ("search", "dairy"));
        Assert.True(byCategory.GetProperty("items").EnumerateArray().All(i => i.GetProperty("isChilled").GetBoolean()));
    }

    [SqlServerFact]
    public async Task A_like_wildcard_is_matched_literally_not_as_match_everything()
    {
        Assert.Equal(0, (await Call("find_items", ("search", "%"))).GetProperty("count").GetInt32());
        Assert.Equal(0, (await Call("find_items", ("search", "_"))).GetProperty("count").GetInt32());
        Assert.Equal(0, (await Call("find_items", ("search", "[a-z]"))).GetProperty("count").GetInt32());
    }

    [SqlServerFact]
    public async Task Lists_are_capped_and_say_when_they_were_cut_off()
    {
        var one = await Call("find_items", ("search", "a"), ("max", 1));
        Assert.Equal(1, one.GetProperty("count").GetInt32());
        Assert.True(one.GetProperty("truncated").GetBoolean());

        var huge = await Call("find_items", ("search", "a"), ("max", 100000));
        Assert.True(huge.GetProperty("count").GetInt32() <= ToolInput.HardMax);

        var all = await Call("find_items", ("search", "Dairy"));   // four items: well under the limit
        Assert.False(all.GetProperty("truncated").GetBoolean());
    }

    // ---- orders --------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Order_status_returns_the_anchor_order_with_its_lines()
    {
        var r = await Call("get_order_status", ("orderNumber", DemoAnchors.ShippedOrder));

        Assert.Equal("Shipped", r.GetProperty("status").GetString());
        Assert.Equal(DemoAnchors.ShippedOrderCarrierRef, r.GetProperty("carrierRef").GetString());
        Assert.Equal("Copperfield Trading", r.GetProperty("customer").GetString());
        Assert.Equal(2, r.GetProperty("lines").GetArrayLength());
        Assert.False(r.GetProperty("isShort").GetBoolean());
        Assert.Equal(r.GetProperty("unitsOrdered").GetInt32(), r.GetProperty("unitsShipped").GetInt32());
    }

    [SqlServerFact]
    public async Task A_short_shipment_is_flagged_with_the_missing_units_visible()
    {
        var r = await Call("get_order_status", ("orderNumber", DemoAnchors.ShortOrder));

        Assert.True(r.GetProperty("isShort").GetBoolean());
        Assert.Equal(50, r.GetProperty("unitsOrdered").GetInt32());
        Assert.Equal(44, r.GetProperty("unitsShipped").GetInt32());
    }

    [SqlServerFact]
    public async Task An_unknown_order_is_found_false()
    {
        Assert.False((await Call("get_order_status", ("orderNumber", "ORD-999999"))).GetProperty("found").GetBoolean());
    }

    [SqlServerFact]
    public async Task Find_orders_filters_by_status_and_by_part_of_the_customer_name()
    {
        var @short = await Call("find_orders", ("status", "short"));
        Assert.Contains(@short.GetProperty("orders").EnumerateArray(), o => o.GetProperty("orderNumber").GetString() == DemoAnchors.ShortOrder);
        Assert.All(@short.GetProperty("orders").EnumerateArray(), o => Assert.Equal("Short", o.GetProperty("status").GetString()));

        var byCustomer = await Call("find_orders", ("customer", "copperfield"));
        Assert.Contains(byCustomer.GetProperty("orders").EnumerateArray(), o => o.GetProperty("orderNumber").GetString() == DemoAnchors.ShippedOrder);
    }

    // ---- inbound -------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Exactly_one_shipment_is_at_dock_R4_and_it_carries_hazardous_goods()
    {
        var r = await Call("get_inbound_shipments", ("status", "Arrived"), ("dockDoor", "r4"));

        var only = Assert.Single(r.GetProperty("shipments").EnumerateArray().ToList());
        Assert.Equal(DemoAnchors.ArrivedAsn, only.GetProperty("asnNumber").GetString());
        Assert.Equal("Brightwell Chemicals", only.GetProperty("supplier").GetString());
        Assert.True(only.GetProperty("containsHazardousGoods").GetBoolean());
        Assert.Equal(270, only.GetProperty("unitsExpected").GetInt32());
    }

    /// <summary>
    /// Found by probing a real model: asked "what is at dock R4 right now?" it omitted the status filter and listed a shipment that was
    /// already Received. The tool now states the answer itself, so an unfiltered result cannot be misread.
    /// </summary>
    [SqlServerFact]
    public async Task Every_shipment_says_whether_it_is_physically_at_the_dock_now()
    {
        var all = await Call("get_inbound_shipments", ("max", 25));
        var shipments = all.GetProperty("shipments").EnumerateArray().ToList();

        Assert.NotEmpty(shipments);
        foreach (var s in shipments)
        {
            var atDock = s.GetProperty("status").GetString() is "Arrived" or "Receiving";
            Assert.Equal(atDock, s.GetProperty("atDockNow").GetBoolean());
        }
        // The data must contain both kinds, or this test would pass without proving anything.
        Assert.Contains(shipments, s => s.GetProperty("atDockNow").GetBoolean());
        Assert.Contains(shipments, s => !s.GetProperty("atDockNow").GetBoolean());

        var anchor = await Call("get_inbound_shipments", ("dockDoor", "R4"), ("status", "Arrived"));
        Assert.True(anchor.GetProperty("shipments")[0].GetProperty("atDockNow").GetBoolean());
    }

    [SqlServerFact]
    public async Task Inbound_shipments_can_be_filtered_by_supplier_name()
    {
        var r = await Call("get_inbound_shipments", ("supplier", "brightwell"));
        Assert.All(r.GetProperty("shipments").EnumerateArray(), s => Assert.Equal("Brightwell Chemicals", s.GetProperty("supplier").GetString()));
        Assert.True(r.GetProperty("count").GetInt32() > 0);
    }

    // ---- returns -------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Return_status_reports_the_graded_return()
    {
        var r = await Call("get_return_status", ("rma", DemoAnchors.GradeCRma));

        Assert.Equal("Inspected", r.GetProperty("status").GetString());
        Assert.Equal("C", r.GetProperty("grade").GetString());
        Assert.StartsWith("ORD-", r.GetProperty("orderNumber").GetString());
    }

    [SqlServerFact]
    public async Task An_uninspected_return_has_a_null_grade_and_an_unknown_return_is_found_false()
    {
        var received = await Call("get_return_status", ("rma", DemoAnchors.ReceivedRma));
        Assert.Equal(JsonValueKind.Null, received.GetProperty("grade").ValueKind);

        Assert.False((await Call("get_return_status", ("rma", "RMA-99999"))).GetProperty("found").GetBoolean());
    }

    [SqlServerFact]
    public async Task Find_returns_filters_by_status_grade_and_reason()
    {
        var waiting = await Call("find_returns", ("status", "Received"));
        Assert.Contains(waiting.GetProperty("returns").EnumerateArray(), x => x.GetProperty("rma").GetString() == DemoAnchors.ReceivedRma);
        Assert.All(waiting.GetProperty("returns").EnumerateArray(), x => Assert.Equal("Received", x.GetProperty("status").GetString()));

        var gradeC = await Call("find_returns", ("grade", "c"));
        Assert.Contains(gradeC.GetProperty("returns").EnumerateArray(), x => x.GetProperty("rma").GetString() == DemoAnchors.GradeCRma);

        var combined = await Call("find_returns", ("status", "Received"), ("reasonCode", "defect"));
        Assert.All(combined.GetProperty("returns").EnumerateArray(), x => Assert.Equal("DEFECT", x.GetProperty("reasonCode").GetString()));
    }

    // ---- suppliers -----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Suppliers_on_a_corrective_action_plan_are_found_with_the_targets_alongside()
    {
        var r = await Call("get_suppliers", ("status", "OnPlan"));

        var only = Assert.Single(r.GetProperty("suppliers").EnumerateArray().ToList());
        Assert.Equal(DemoAnchors.OnPlanSupplier, only.GetProperty("name").GetString());
        Assert.Equal(DemoAnchors.OnPlanSupplierOtif, only.GetProperty("otifPct").GetDecimal());
        Assert.True(only.GetProperty("onCorrectiveActionPlan").GetBoolean());
        Assert.False(only.GetProperty("meetsOtifTarget").GetBoolean());
        Assert.Equal(95m, r.GetProperty("otifTargetPct").GetDecimal());
        Assert.Equal(98m, r.GetProperty("asnAccuracyTargetPct").GetDecimal());
    }

    [SqlServerFact]
    public async Task Suppliers_are_listed_worst_on_time_first()
    {
        var r = await Call("get_suppliers");
        var otifs = r.GetProperty("suppliers").EnumerateArray().Select(s => s.GetProperty("otifPct").GetDecimal()).ToList();
        Assert.Equal(otifs.Order().ToList(), otifs);
        Assert.Equal(8, otifs.Count);
    }

    // ---- the guarantees that matter most -------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Hostile_text_in_every_free_text_filter_is_data_not_sql()
    {
        var before = await RowCounts();
        const string hostile = "'; DROP TABLE wms.Orders; DROP TABLE wms.Items;--";

        await Call("find_items", ("search", hostile));
        await Call("find_orders", ("customer", hostile));
        await Call("get_inbound_shipments", ("supplier", hostile));
        await Call("get_suppliers", ("name", hostile));

        Assert.Equal(before, await RowCounts());   // every table still exists with every row
    }

    [SqlServerFact]
    public async Task Running_every_tool_changes_nothing()
    {
        var before = await RowCounts();

        foreach (var (tool, args) in new (string, (string, object?)[])[]
                 {
                     ("get_stock_level", [("sku", "SKU-1042")]), ("find_items", [("search", "a")]),
                     ("get_order_status", [("orderNumber", "ORD-100245")]), ("find_orders", []),
                     ("get_inbound_shipments", []), ("get_return_status", [("rma", "RMA-7005")]),
                     ("find_returns", []), ("get_suppliers", []),
                 })
            await Call(tool, args);

        Assert.Equal(before, await RowCounts());
    }

    /// <summary>
    /// Regression: impersonation by a database user confines the session to that database, and the connection pool's own reset then
    /// failed on reuse with "the session is in the kill state". Only visible once a SECOND call reused a pooled connection.
    /// </summary>
    [SqlServerFact]
    public async Task Pooled_connections_are_reusable_after_impersonation_sequentially_and_concurrently()
    {
        for (var i = 0; i < 12; i++)
            Assert.True((await Call("get_stock_level", ("sku", "SKU-1042"))).GetProperty("found").GetBoolean());

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            i % 2 == 0 ? Call("get_stock_level", ("sku", "SKU-1042")) : Call("find_orders", ("status", "Delivered"))));
        Assert.Equal(40, results.Length);
        Assert.All(results.Where((_, i) => i % 2 == 0), r => Assert.Equal(DemoAnchors.StockTotalOnHand, r.GetProperty("unitsOnHand").GetInt32()));
    }

    [SqlServerFact]
    public async Task A_session_that_is_disposed_is_reverted_so_the_next_user_of_the_pooled_connection_is_not_impersonated()
    {
        await using (var first = await ReadOnlySession.OpenAsync(fixture.Connection, default))
            Assert.Equal("tool_reader", await Scalar<string>(first.Connection, "SELECT USER_NAME()"));

        // A plain pooled connection to the same database must not inherit the read-only identity.
        await using var plain = new SqlConnection(fixture.Connection);
        await plain.OpenAsync();
        Assert.NotEqual("tool_reader", await Scalar<string>(plain, "SELECT USER_NAME()"));
    }

    [SqlServerFact]
    public async Task The_tools_session_runs_as_the_read_only_user_and_the_database_itself_refuses_writes()
    {
        await using var session = await ReadOnlySession.OpenAsync(fixture.Connection, default);
        var c = session.Connection;

        Assert.Equal("tool_reader", await Scalar<string>(c, "SELECT USER_NAME()"));
        Assert.True(await Scalar<int>(c, "SELECT COUNT(*) FROM wms.Items") > 0);   // can read
        var before = await RowCounts();

        foreach (var sql in new[]
                 {
                     "UPDATE wms.StockLevels SET QtyOnHand = 0",
                     "DELETE FROM wms.Orders",
                     "INSERT wms.Customers VALUES (999, 'Intruder Ltd')",
                     "DROP TABLE wms.Items",
                     "CREATE TABLE dbo.Evil (Id int)",
                     "TRUNCATE TABLE wms.Returns",
                 })
        {
            await Assert.ThrowsAsync<SqlException>(async () =>
            {
                await using var cmd = new SqlCommand(sql, c);
                await cmd.ExecuteNonQueryAsync();
            });
        }

        // Every attempt threw, AND nothing changed: all tables still exist with every row, and no stray table appeared.
        Assert.Equal(before, await RowCounts());
        Assert.Equal(0, await ScalarOnFixture<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'Evil'"));

        // The marker table is not for tools either.
        await Assert.ThrowsAsync<SqlException>(async () =>
        {
            await using var cmd = new SqlCommand("SELECT * FROM dbo.DemoMarker", c);
            await cmd.ExecuteScalarAsync();
        });
    }

    private async Task<T> ScalarOnFixture<T>(string sql)
    {
        await using var c = new SqlConnection(fixture.Connection);
        await c.OpenAsync();
        return await Scalar<T>(c, sql);
    }

    private async Task<string> RowCounts()
    {
        await using var c = new SqlConnection(fixture.Connection);
        await c.OpenAsync();
        var parts = new List<string>();
        foreach (var table in DemoSchema.TableLoadOrder)
            parts.Add($"{table}={await Scalar<int>(c, $"SELECT COUNT(*) FROM {table}")}");   // names come from our own constant list
        return string.Join(",", parts);
    }

    private static async Task<T> Scalar<T>(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }
}
