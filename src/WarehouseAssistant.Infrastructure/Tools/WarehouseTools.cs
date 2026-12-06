using System.ComponentModel;
using System.Reflection;
using Dapper;
using Microsoft.Extensions.AI;

namespace WarehouseAssistant.Infrastructure.Tools;

// ---- result shapes: what the model sees (serialised to camelCase JSON) -----------------------------------------------------

public sealed record NotFound(bool Found, string Message);

public sealed record LocationStock(string Location, int OnHand, int Allocated, string Status);
public sealed record StockLevelResult(
    bool Found, string Sku, string Description, string Category, bool IsHazmat, bool IsChilled, int ReorderPoint,
    int UnitsOnHand, int UnitsQuarantined, int UnitsOnHold, int UnitsAllocated, int AvailableToPromise, bool BelowReorderPoint,
    IReadOnlyList<LocationStock> Locations);

public sealed record ItemSummary(string Sku, string Description, string Category, bool IsHazmat, bool IsChilled);
public sealed record FindItemsResult(int Count, bool Truncated, IReadOnlyList<ItemSummary> Items);

public sealed record OrderLineInfo(string Sku, string Description, int QtyOrdered, int QtyShipped);
public sealed record OrderStatusResult(
    bool Found, string OrderNumber, string Customer, string Status, DateTime OrderedUtc, DateTime? ShippedUtc, DateTime? DeliveredUtc,
    string? CarrierRef, int UnitsOrdered, int UnitsShipped, bool IsShort, IReadOnlyList<OrderLineInfo> Lines);
public sealed record OrderSummary(string OrderNumber, string Customer, string Status, DateTime OrderedUtc, DateTime? ShippedUtc, DateTime? DeliveredUtc, string? CarrierRef);
public sealed record FindOrdersResult(int Count, bool Truncated, IReadOnlyList<OrderSummary> Orders);

public sealed record ShipmentInfo(string AsnNumber, string Supplier, string Status, DateTime ExpectedDate, string DockDoor, int LineCount, int UnitsExpected, bool ContainsHazardousGoods, bool AtDockNow);
public sealed record ShipmentsResult(int Count, bool Truncated, IReadOnlyList<ShipmentInfo> Shipments);

public sealed record ReturnInfo(string Rma, string OrderNumber, string Customer, string ReasonCode, string Status, string? Grade, DateTime? ReceivedUtc, DateTime? CreditNoteUtc);
public sealed record FindReturnsResult(int Count, bool Truncated, IReadOnlyList<ReturnInfo> Returns);

public sealed record SupplierInfo(string Name, string Status, decimal OtifPct, decimal AsnAccuracyPct, bool OnCorrectiveActionPlan, bool MeetsOtifTarget, bool MeetsAsnAccuracyTarget);
public sealed record SuppliersResult(int Count, bool Truncated, decimal OtifTargetPct, decimal AsnAccuracyTargetPct, IReadOnlyList<SupplierInfo> Suppliers);

/// <summary>
/// The Phase 2 data tools: eight narrow, read-only questions the model may ask the live warehouse database.
///
/// Rules every tool follows:
///  - the model never writes SQL: each tool runs one fixed, parameterised query;
///  - every argument is validated (<see cref="ToolInput"/>) before touching the database; bad input returns a
///    <see cref="ToolError"/> the model can read and correct, not an exception;
///  - lists are capped (default 10, hard maximum 25) and say when they were cut off;
///  - queries run as the read-only <c>tool_reader</c> user (<see cref="ReadOnlySession"/>);
///  - failures of the database itself are NOT hidden: they throw, so the API reports an outage instead of letting the model
///    improvise an answer from nothing.
/// </summary>
public sealed class WarehouseTools(string connectionString)
{
    /// <summary>Targets from the supplier onboarding procedure (SOP-SUP-07). Shown alongside the numbers so the model need not guess.</summary>
    public const decimal OtifTargetPct = 95m;
    public const decimal AsnAccuracyTargetPct = 98m;

    private const int CommandTimeoutSeconds = 10;

    /// <summary>The tools as the model sees them. Names are snake_case verbs; descriptions say WHEN to use each one.</summary>
    public IReadOnlyList<AIFunction> CreateTools()
    {
        // Keep null fields in results: an explicit "grade": null ("not inspected yet") is clearer to a model than a missing key.
        var serializer = new System.Text.Json.JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        };

        AIFunction Make(string name, string method) =>
            AIFunctionFactory.Create(typeof(WarehouseTools).GetMethod(method, BindingFlags.Public | BindingFlags.Instance)!, this,
                new AIFunctionFactoryOptions { Name = name, SerializerOptions = serializer });

        return
        [
            Make("get_stock_level", nameof(GetStockLevelAsync)),
            Make("find_items", nameof(FindItemsAsync)),
            Make("get_order_status", nameof(GetOrderStatusAsync)),
            Make("find_orders", nameof(FindOrdersAsync)),
            Make("get_inbound_shipments", nameof(GetInboundShipmentsAsync)),
            Make("get_return_status", nameof(GetReturnStatusAsync)),
            Make("find_returns", nameof(FindReturnsAsync)),
            Make("get_suppliers", nameof(GetSuppliersAsync)),
        ];
    }

    // ---- stock ---------------------------------------------------------------------------------------------------------

    [Description("Current stock for ONE item from the live warehouse database. Use it for questions like 'how many units of SKU-1042 are left in stock?'. " +
                 "Returns: unitsOnHand (everything physically present, including damaged stock), unitsQuarantined (damaged stock in the quarantine cage, NOT sellable), " +
                 "unitsOnHold, unitsAllocated (reserved for open orders), and availableToPromise (sellable units on hand minus allocated). " +
                 "When asked how many are 'left' or 'available', report availableToPromise and mention any quarantined units. Also lists stock per location. " +
                 "Returns found=false if the SKU does not exist. If you only know a product name, call find_items first.")]
    public async Task<object> GetStockLevelAsync(
        [Description("The SKU code, for example SKU-1042.")] string sku,
        CancellationToken cancellationToken = default)
    {
        var s = ToolInput.Sku(sku, out var error);
        if (s is null) return error!;

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        using var grid = await connection.QueryMultipleAsync(new CommandDefinition(
            """
            SELECT Sku, Description, Category, IsHazmat, IsChilled, ReorderPoint FROM wms.Items WHERE Sku = @sku;
            SELECT LocationCode AS Location, QtyOnHand AS OnHand, QtyAllocated AS Allocated, Status
              FROM wms.StockLevels WHERE Sku = @sku ORDER BY LocationCode;
            """,
            new { sku = s }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

        var item = await grid.ReadSingleOrDefaultAsync<ItemRow>();
        if (item is null) return new NotFound(false, $"No item with SKU {s} exists.");
        var locations = (await grid.ReadAsync<LocationStock>()).ToList();

        var onHand = locations.Sum(l => l.OnHand);
        var allocated = locations.Sum(l => l.Allocated);
        var sellable = locations.Where(l => l.Status == "Available").Sum(l => l.OnHand);
        var available = Math.Max(0, sellable - allocated);
        return new StockLevelResult(true, item.Sku, item.Description, item.Category, item.IsHazmat, item.IsChilled, item.ReorderPoint,
            onHand, locations.Where(l => l.Status == "Quarantine").Sum(l => l.OnHand), locations.Where(l => l.Status == "Hold").Sum(l => l.OnHand),
            allocated, available, available < item.ReorderPoint, locations);
    }

    [Description("Search the item catalogue by words in the description, category or SKU. Use it when the user names a product but not a SKU " +
                 "('storage bin', 'aerosol', 'yoghurt'), then pass the SKU to get_stock_level. Returns matching items, flags for hazardous and chilled goods.")]
    public async Task<object> FindItemsAsync(
        [Description("A word or short phrase to look for, for example 'storage bin'.")] string search,
        [Description("Maximum items to return (1 to 25, default 10).")] int? max = null,
        CancellationToken cancellationToken = default)
    {
        var pattern = ToolInput.SearchPattern(search, "search", required: true, out var error);
        if (pattern is null) return error!;
        var take = ToolInput.Max(max);

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var rows = (await connection.QueryAsync<ItemSummary>(new CommandDefinition(
            """
            SELECT TOP (@take) Sku, Description, Category, IsHazmat, IsChilled FROM wms.Items
            WHERE Description LIKE @p ESCAPE '\' OR Category LIKE @p ESCAPE '\' OR Sku LIKE @p ESCAPE '\'
            ORDER BY Sku
            """,
            new { p = pattern, take = take + 1 }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
        return new FindItemsResult(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    // ---- orders --------------------------------------------------------------------------------------------------------

    [Description("Status and contents of ONE customer order. Use it for 'where is order ORD-100245?' or 'did order X ship complete?'. " +
                 "Returns the customer, status (Picking, Packed, Shipped, Delivered or Short), the key timestamps (UTC), the carrier reference, " +
                 "units ordered versus shipped, whether the order shipped short, and every order line. Returns found=false if the order does not exist.")]
    public async Task<object> GetOrderStatusAsync(
        [Description("The order number, for example ORD-100245.")] string orderNumber,
        CancellationToken cancellationToken = default)
    {
        var n = ToolInput.OrderNumber(orderNumber, out var error);
        if (n is null) return error!;

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        using var grid = await connection.QueryMultipleAsync(new CommandDefinition(
            """
            SELECT o.OrderNumber, c.Name AS Customer, o.Status, o.OrderedUtc, o.ShippedUtc, o.DeliveredUtc, o.CarrierRef
              FROM wms.Orders o JOIN wms.Customers c ON c.CustomerId = o.CustomerId WHERE o.OrderNumber = @n;
            SELECT l.Sku, i.Description, l.QtyOrdered, l.QtyShipped
              FROM wms.OrderLines l JOIN wms.Items i ON i.Sku = l.Sku WHERE l.OrderNumber = @n ORDER BY l.Sku;
            """,
            new { n }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

        var order = await grid.ReadSingleOrDefaultAsync<OrderSummary>();
        if (order is null) return new NotFound(false, $"No order {n} exists.");
        var lines = (await grid.ReadAsync<OrderLineInfo>()).ToList();

        var shipped = order.Status is "Shipped" or "Delivered" or "Short";
        var isShort = order.Status == "Short" || (shipped && lines.Any(l => l.QtyShipped < l.QtyOrdered));
        return new OrderStatusResult(true, order.OrderNumber, order.Customer, order.Status, order.OrderedUtc, order.ShippedUtc, order.DeliveredUtc,
            order.CarrierRef, lines.Sum(l => l.QtyOrdered), lines.Sum(l => l.QtyShipped), isShort, lines);
    }

    [Description("List customer orders, newest first, optionally filtered. Use it for 'which orders shipped short?', 'what is still being picked?', " +
                 "or 'orders for a customer'. Status is one of Picking, Packed, Shipped, Delivered, Short. Customer is part of a company name.")]
    public async Task<object> FindOrdersAsync(
        [Description("Optional status filter: Picking, Packed, Shipped, Delivered or Short.")] string? status = null,
        [Description("Optional part of the customer's company name.")] string? customer = null,
        [Description("Maximum orders to return (1 to 25, default 10).")] int? max = null,
        CancellationToken cancellationToken = default)
    {
        var st = ToolInput.OneOf(status, ToolInput.OrderStatuses, "status", out var e1);
        if (e1 is not null) return e1;
        var cust = ToolInput.SearchPattern(customer, "customer", required: false, out var e2);
        if (e2 is not null) return e2;
        var take = ToolInput.Max(max);

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var rows = (await connection.QueryAsync<OrderSummary>(new CommandDefinition(
            """
            SELECT TOP (@take) o.OrderNumber, c.Name AS Customer, o.Status, o.OrderedUtc, o.ShippedUtc, o.DeliveredUtc, o.CarrierRef
              FROM wms.Orders o JOIN wms.Customers c ON c.CustomerId = o.CustomerId
             WHERE (@status IS NULL OR o.Status = @status) AND (@customer IS NULL OR c.Name LIKE @customer ESCAPE '\')
             ORDER BY o.OrderedUtc DESC, o.OrderNumber
            """,
            new { status = st, customer = cust, take = take + 1 }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
        return new FindOrdersResult(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    // ---- inbound -------------------------------------------------------------------------------------------------------

    [Description("List inbound supplier shipments (ASNs), newest expected date first, optionally filtered. Use it for 'what is at dock R4 right now?' " +
                 "(status Arrived, dockDoor R4), 'what is arriving soon?' (status Scheduled), or 'shipments from a supplier'. " +
                 "Returns supplier, status (Scheduled, Arrived, Receiving, Received, Rejected), expected date, dock door, line and unit counts, " +
                 "whether any line is hazardous goods (which have special receiving rules), and atDockNow: true only for shipments that are physically at the dock " +
                 "(status Arrived or Receiving). For 'what is at dock R4 right now?' use only the shipments where atDockNow is true; Received shipments are finished and " +
                 "Scheduled ones have not arrived.")]
    public async Task<object> GetInboundShipmentsAsync(
        [Description("Optional status filter: Scheduled, Arrived, Receiving, Received or Rejected.")] string? status = null,
        [Description("Optional dock door: R1 to R6 are receiving doors.")] string? dockDoor = null,
        [Description("Optional part of the supplier's name.")] string? supplier = null,
        [Description("Maximum shipments to return (1 to 25, default 10).")] int? max = null,
        CancellationToken cancellationToken = default)
    {
        var st = ToolInput.OneOf(status, ToolInput.InboundStatuses, "status", out var e1);
        if (e1 is not null) return e1;
        var dock = ToolInput.DockDoor(dockDoor, out var e2);
        if (e2 is not null) return e2;
        var sup = ToolInput.SearchPattern(supplier, "supplier", required: false, out var e3);
        if (e3 is not null) return e3;
        var take = ToolInput.Max(max);

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var rows = (await connection.QueryAsync<ShipmentInfo>(new CommandDefinition(
            """
            SELECT TOP (@take) i.AsnNumber, s.Name AS Supplier, i.Status, i.ExpectedDate, i.DockDoor,
                   (SELECT COUNT(*) FROM wms.InboundLines l WHERE l.AsnNumber = i.AsnNumber) AS LineCount,
                   (SELECT ISNULL(SUM(l.QtyExpected), 0) FROM wms.InboundLines l WHERE l.AsnNumber = i.AsnNumber) AS UnitsExpected,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM wms.InboundLines l JOIN wms.Items it ON it.Sku = l.Sku
                                           WHERE l.AsnNumber = i.AsnNumber AND it.IsHazmat = 1) THEN 1 ELSE 0 END AS bit) AS ContainsHazardousGoods,
                   CAST(CASE WHEN i.Status IN ('Arrived', 'Receiving') THEN 1 ELSE 0 END AS bit) AS AtDockNow
              FROM wms.InboundShipments i JOIN wms.Suppliers s ON s.SupplierId = i.SupplierId
             WHERE (@status IS NULL OR i.Status = @status) AND (@dock IS NULL OR i.DockDoor = @dock)
               AND (@supplier IS NULL OR s.Name LIKE @supplier ESCAPE '\')
             ORDER BY i.ExpectedDate DESC, i.AsnNumber
            """,
            new { status = st, dock, supplier = sup, take = take + 1 }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
        return new ShipmentsResult(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    // ---- returns -------------------------------------------------------------------------------------------------------

    [Description("Status of ONE customer return (RMA). Use it for 'what happened to RMA-7005?'. Returns the order, customer, reason code " +
                 "(WRONG, DEFECT, TRANSIT, OVER), status (Authorised, Received, Inspected, Credited, Refused), inspection grade (A, B or C, once inspected) " +
                 "and dates (UTC). Returns found=false if the RMA does not exist.")]
    public async Task<object> GetReturnStatusAsync(
        [Description("The RMA number, for example RMA-7005.")] string rma,
        CancellationToken cancellationToken = default)
    {
        var r = ToolInput.Rma(rma, out var error);
        if (r is null) return error!;

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var row = await connection.QuerySingleOrDefaultAsync<ReturnInfo>(new CommandDefinition(ReturnSelect("TOP (1)") + " WHERE r.Rma = @rma",
            new { rma = r }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
        return row is null ? new NotFound(false, $"No return {r} exists.") : row;
    }

    [Description("List customer returns, optionally filtered. Use it for 'which returns are waiting for inspection?' (status Received), " +
                 "'returns graded C', or 'returns of defective goods' (reasonCode DEFECT).")]
    public async Task<object> FindReturnsAsync(
        [Description("Optional status filter: Authorised, Received, Inspected, Credited or Refused.")] string? status = null,
        [Description("Optional inspection grade filter: A, B or C.")] string? grade = null,
        [Description("Optional reason code filter: WRONG, DEFECT, TRANSIT or OVER.")] string? reasonCode = null,
        [Description("Maximum returns to return (1 to 25, default 10).")] int? max = null,
        CancellationToken cancellationToken = default)
    {
        var st = ToolInput.OneOf(status, ToolInput.ReturnStatuses, "status", out var e1);
        if (e1 is not null) return e1;
        var gr = ToolInput.Grade(grade, out var e2);
        if (e2 is not null) return e2;
        var rc = ToolInput.OneOf(reasonCode, ToolInput.ReturnReasons, "reasonCode", out var e3);
        if (e3 is not null) return e3;
        var take = ToolInput.Max(max);

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var rows = (await connection.QueryAsync<ReturnInfo>(new CommandDefinition(
            ReturnSelect("TOP (@take)") +
            """
             WHERE (@status IS NULL OR r.Status = @status) AND (@grade IS NULL OR r.Grade = @grade) AND (@reason IS NULL OR r.ReasonCode = @reason)
             ORDER BY r.Rma
            """,
            new { status = st, grade = gr, reason = rc, take = take + 1 }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
        return new FindReturnsResult(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    private static string ReturnSelect(string top) =>
        $"""
         SELECT {top} r.Rma, r.OrderNumber, c.Name AS Customer, r.ReasonCode, r.Status, CAST(r.Grade AS nvarchar(1)) AS Grade, r.ReceivedUtc, r.CreditNoteUtc
           FROM wms.Returns r JOIN wms.Orders o ON o.OrderNumber = r.OrderNumber JOIN wms.Customers c ON c.CustomerId = o.CustomerId
         """;   // {top} is one of two constants chosen in this file, never input

    // ---- suppliers -----------------------------------------------------------------------------------------------------

    [Description("Supplier performance, worst on-time-in-full first, optionally filtered. Use it for 'which suppliers are on a corrective action plan?' " +
                 "(status OnPlan), 'how is supplier X performing?', or 'which suppliers are restricted?'. Returns on-time-in-full % (target 95), " +
                 "ASN accuracy % (target 98), and flags for meeting each target. Status is Approved, OnPlan (corrective action plan) or Restricted.")]
    public async Task<object> GetSuppliersAsync(
        [Description("Optional status filter: Approved, OnPlan or Restricted.")] string? status = null,
        [Description("Optional part of the supplier's name.")] string? name = null,
        [Description("Maximum suppliers to return (1 to 25, default 10).")] int? max = null,
        CancellationToken cancellationToken = default)
    {
        var st = ToolInput.OneOf(status, ToolInput.SupplierStatuses, "status", out var e1);
        if (e1 is not null) return e1;
        var nm = ToolInput.SearchPattern(name, "name", required: false, out var e2);
        if (e2 is not null) return e2;
        var take = ToolInput.Max(max);

        await using var session = await ReadOnlySession.OpenAsync(connectionString, cancellationToken);
        var connection = session.Connection;
        var rows = (await connection.QueryAsync<SupplierRow>(new CommandDefinition(
            """
            SELECT TOP (@take) Name, Status, OtifPct, AsnAccuracyPct FROM wms.Suppliers
             WHERE (@status IS NULL OR Status = @status) AND (@name IS NULL OR Name LIKE @name ESCAPE '\')
             ORDER BY OtifPct, Name
            """,
            new { status = st, name = nm, take = take + 1 }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();

        var shown = rows.Take(take).Select(r => new SupplierInfo(r.Name, r.Status, r.OtifPct, r.AsnAccuracyPct,
            r.Status == "OnPlan", r.OtifPct >= OtifTargetPct, r.AsnAccuracyPct >= AsnAccuracyTargetPct)).ToList();
        return new SuppliersResult(shown.Count, rows.Count > take, OtifTargetPct, AsnAccuracyTargetPct, shown);
    }

    // Row shapes for Dapper (column names must match the aliases above).
    private sealed record ItemRow(string Sku, string Description, string Category, bool IsHazmat, bool IsChilled, int ReorderPoint);
    private sealed record SupplierRow(string Name, string Status, decimal OtifPct, decimal AsnAccuracyPct);
}
