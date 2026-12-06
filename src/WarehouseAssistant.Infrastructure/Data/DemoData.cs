namespace WarehouseAssistant.Infrastructure.Data;

// Row shapes for the demo warehouse database. Plain records; column names match the table columns exactly,
// because the bulk loader maps properties to columns by name.
public sealed record ItemRow(string Sku, string Description, string Category, decimal UnitCost, bool IsHazmat, bool IsChilled, int ReorderPoint);
public sealed record LocationRow(string LocationCode, string Zone, string Kind);
public sealed record StockLevelRow(string Sku, string LocationCode, int QtyOnHand, int QtyAllocated, string Status, DateTime? LastCountedUtc);
public sealed record SupplierRow(int SupplierId, string Name, string Status, decimal OtifPct, decimal AsnAccuracyPct);
public sealed record InboundShipmentRow(string AsnNumber, int SupplierId, DateTime ExpectedDate, string DockDoor, string Status);
public sealed record InboundLineRow(string AsnNumber, string Sku, int QtyExpected, int? QtyReceived);
public sealed record CustomerRow(int CustomerId, string Name);
public sealed record OrderRow(string OrderNumber, int CustomerId, DateTime OrderedUtc, string Status, DateTime? ShippedUtc, DateTime? DeliveredUtc, string? CarrierRef);
public sealed record OrderLineRow(string OrderNumber, string Sku, int QtyOrdered, int QtyShipped);
public sealed record ReturnRow(string Rma, string OrderNumber, string ReasonCode, string Status, string? Grade, DateTime? ReceivedUtc, DateTime? CreditNoteUtc);

public sealed record DemoDataSet(
    IReadOnlyList<ItemRow> Items,
    IReadOnlyList<LocationRow> Locations,
    IReadOnlyList<StockLevelRow> StockLevels,
    IReadOnlyList<SupplierRow> Suppliers,
    IReadOnlyList<InboundShipmentRow> InboundShipments,
    IReadOnlyList<InboundLineRow> InboundLines,
    IReadOnlyList<CustomerRow> Customers,
    IReadOnlyList<OrderRow> Orders,
    IReadOnlyList<OrderLineRow> OrderLines,
    IReadOnlyList<ReturnRow> Returns);

/// <summary>
/// Hand-set rows with KNOWN values. Tests and the Phase 2 evaluation use them as ground truth ("SKU-1042 has 137 units
/// on hand, of which 12 are in quarantine"), so an answer can be checked exactly instead of by eye.
/// </summary>
public static class DemoAnchors
{
    // SKU-1042 is the SKU used in the project brief. Three rows: two sellable locations and the damaged-goods cage.
    public const string StockSku = "SKU-1042";
    public const int StockTotalOnHand = 137;           // 40 + 85 + 12
    public const int StockQuarantined = 12;            // in Q-1, Status 'Quarantine'
    public const int StockAllocated = 10;              // reserved for open orders
    public const int StockAvailableToPromise = 115;    // (40 + 85) sellable on hand, minus 10 allocated

    public const string ShippedOrder = "ORD-100245";   // Shipped, with a carrier reference
    public const string ShippedOrderCarrierRef = "CRR-88231";
    public const string ShortOrder = "ORD-100250";     // Status 'Short': shipped with fewer items than ordered
    public const string ArrivedAsn = "ASN-50017";      // At dock door R4 right now; its lines are hazardous goods
    public const string ArrivedAsnDock = "R4";
    public const string ReceivedRma = "RMA-7003";      // Received, not yet inspected
    public const string GradeCRma = "RMA-7005";        // Inspected, Grade C
    public const string OnPlanSupplier = "Cinder Cold Foods";   // Supplier on a corrective action plan
    public const decimal OnPlanSupplierOtif = 88.0m;
}

/// <summary>
/// Generates the whole demo dataset deterministically: same code, same output, every time (fixed random seed and a fixed
/// "as of" date, never the clock). All names are invented; nothing here comes from a real system.
/// The data respects the policy documents on purpose, so mixed questions can be asked later: hazardous goods sit in HZ-1,
/// chilled goods in the cold room, damaged stock in quarantine cage Q-1 with Status 'Quarantine'.
/// </summary>
public static class DemoData
{
    /// <summary>Bump when the generated data changes in a way tests or evaluations should notice.</summary>
    public const int SeedVersion = 1;

    /// <summary>"Now" for the demo dataset. A constant, so results never depend on when you run anything.</summary>
    public static readonly DateTime AsOfUtc = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    // (description, category, hazmat, chilled, unit cost). SKU-1001 to SKU-1046 in this order.
    private static readonly (string Description, string Category, bool Hazmat, bool Chilled, decimal Cost)[] Catalogue =
    [
        ("Cardboard carton small", "Packaging", false, false, 0.45m),
        ("Cardboard carton medium", "Packaging", false, false, 0.70m),
        ("Cardboard carton large", "Packaging", false, false, 1.05m),
        ("Stretch wrap roll 500mm", "Packaging", false, false, 6.80m),
        ("Packing tape 48mm", "Packaging", false, false, 1.20m),
        ("Bubble wrap roll 10m", "Packaging", false, false, 7.40m),
        ("Pallet label roll", "Packaging", false, false, 3.90m),
        ("Safety gloves pair", "Safety", false, false, 2.10m),
        ("Safety goggles", "Safety", false, false, 4.60m),
        ("High-visibility vest", "Safety", false, false, 5.30m),
        ("Steel shelving bracket", "Hardware", false, false, 3.25m),
        ("Wall anchor pack 50", "Hardware", false, false, 4.10m),
        ("Cable tie pack 100", "Hardware", false, false, 2.35m),
        ("Hand trolley", "Equipment", false, false, 64.00m),
        ("Pallet jack", "Equipment", false, false, 289.00m),
        ("Label printer ribbon", "Office", false, false, 8.90m),
        ("Thermal label roll 100x150", "Office", false, false, 4.75m),
        ("A4 copier paper box", "Office", false, false, 22.50m),
        ("Desk organiser", "Office", false, false, 9.99m),
        ("LED work light", "Hardware", false, false, 18.40m),
        ("Extension lead 5m", "Hardware", false, false, 11.60m),
        ("Plastic crate 40L", "Storage", false, false, 7.80m),
        ("Plastic crate 80L", "Storage", false, false, 12.90m),
        ("Wire basket", "Storage", false, false, 14.20m),
        ("Foam insert sheet", "Packaging", false, false, 2.60m),
        ("Corner protector pack 20", "Packaging", false, false, 3.45m),
        ("Strapping band roll", "Packaging", false, false, 16.80m),
        ("Fragile sticker roll", "Packaging", false, false, 2.95m),
        ("Hazard diamond label roll", "Labels", false, false, 6.15m),
        ("Absorbent spill pad pack", "Safety", false, false, 21.00m),
        ("Solvent thinner 5L", "Chemicals", true, false, 24.50m),
        ("Aerosol paint can red", "Chemicals", true, false, 4.80m),
        ("Aerosol paint can black", "Chemicals", true, false, 4.80m),
        ("Pool chlorine tablets 10kg", "Chemicals", true, false, 58.00m),
        ("Drain cleaner 1L", "Chemicals", true, false, 6.70m),
        ("Lithium battery pack 18650", "Batteries", true, false, 12.40m),
        ("Aerosol lubricant", "Chemicals", true, false, 5.25m),
        ("Chilled yoghurt tray", "Dairy", false, true, 9.60m),
        ("Chilled juice carton 1L", "Dairy", false, true, 1.85m),
        ("Chilled cheese block 2kg", "Dairy", false, true, 17.20m),
        ("Chilled dessert pack", "Dairy", false, true, 6.40m),
        ("Heavy duty storage bin 60L", "Storage", false, false, 15.90m),   // this is SKU-1042, the anchor SKU
        ("Storage lid 60L", "Storage", false, false, 3.80m),
        ("Rubber floor mat", "Equipment", false, false, 27.50m),
        ("First aid kit", "Safety", false, false, 19.90m),
        ("Fire blanket", "Safety", false, false, 13.50m),
    ];

    private static readonly string[] SupplierNames =
    [
        "Alder Packaging Co", "Brightwell Chemicals", "Cinder Cold Foods", "Delmar Plastics",
        "Everly Batteries", "Fairhaven Tools", "Glenrock Paper", "Harlow Safety Supply",
    ];

    private static readonly string[] CustomerNames =
    [
        "Harbor Retail Ltd", "Pinecrest Hardware", "Ridgeway Stores", "Meadowbank Supplies", "Copperfield Trading",
        "Northgate Wholesale", "Stonebridge Outfitters", "Willow & Oak Home", "Tidewater Goods", "Foxhall Distribution",
        "Larkspur Markets", "Ironwood Builders Merchants",
    ];

    /// <summary>Fingerprint of the generated rows AND the schema. Stored in the database so code and data can never silently drift apart.</summary>
    public static string ComputeHash(DemoDataSet data) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { data, schema = DemoSchema.Statements })))).ToLowerInvariant();

    public static DemoDataSet Generate()
    {
        var rng = new Random(20261101);

        // Nothing generated may be dated after "now": the dataset describes a single moment in time.
        static DateTime Cap(DateTime d) => d > AsOfUtc ? AsOfUtc : d;

        // ---- items: SKU-1001 .. SKU-1046 in catalogue order (so SKU-1042 is the 42nd entry) -----------------------------
        var items = Catalogue.Select((c, i) => new ItemRow(
            $"SKU-{1001 + i}", c.Description, c.Category, c.Cost, c.Hazmat, c.Chilled,
            ReorderPoint: c.Hazmat ? 30 : c.Chilled ? 60 : 50 + rng.Next(0, 5) * 10)).ToList();

        // ---- locations -------------------------------------------------------------------------------------------------
        var locations = new List<LocationRow>();
        for (var d = 1; d <= 6; d++) locations.Add(new($"R{d}", "RECV", "Dock"));
        for (var d = 1; d <= 8; d++) locations.Add(new($"D{d}", "DISP", "Dock"));
        for (var p = 1; p <= 16; p++) locations.Add(new($"PICK-A-{p:00}", "PICK", "Pick"));
        for (var b = 1; b <= 12; b++) locations.Add(new($"BULK-B-{b:00}", "BULK", "Bulk"));
        locations.Add(new("COLD-01", "COLD", "ColdRoom"));
        locations.Add(new("COLD-02", "COLD", "ColdRoom"));
        locations.Add(new("HZ-1", "HAZ", "HazmatStore"));
        locations.Add(new("Q-H", "HAZ", "HazmatQuarantine"));
        locations.Add(new("Q-1", "QUAR", "Quarantine"));
        locations.Add(new("RET-1", "RET", "ReturnsInspection"));

        // ---- stock -----------------------------------------------------------------------------------------------------
        var stock = new List<StockLevelRow>();
        DateTime Counted() => AsOfUtc.AddDays(-rng.Next(1, 90));
        foreach (var item in items)
        {
            if (item.Sku == DemoAnchors.StockSku) continue;   // set by hand below

            if (item.IsChilled)
            {
                var onHand = rng.Next(40, 240);
                stock.Add(new(item.Sku, rng.Next(2) == 0 ? "COLD-01" : "COLD-02", onHand, rng.Next(0, onHand / 4), "Available", Counted()));
            }
            else if (item.IsHazmat)
            {
                var cap = item.Description.StartsWith("Aerosol") ? 220 : 120;   // keeps the aerosol total well under the 2,000-unit cap
                var onHand = rng.Next(20, cap);
                stock.Add(new(item.Sku, "HZ-1", onHand, rng.Next(0, onHand / 5), "Available", Counted()));
            }
            else
            {
                var pickQty = rng.Next(10, 120);
                stock.Add(new(item.Sku, $"PICK-A-{rng.Next(1, 17):00}", pickQty, rng.Next(0, pickQty / 3), "Available", Counted()));
                if (rng.Next(3) > 0)   // roughly two thirds also have bulk stock
                {
                    var bulkQty = rng.Next(100, 900);
                    stock.Add(new(item.Sku, $"BULK-B-{rng.Next(1, 13):00}", bulkQty, 0, "Available", Counted()));
                }
            }
        }
        // Damaged general stock waits in the quarantine cage; it is not sellable (Status 'Quarantine').
        foreach (var sku in new[] { "SKU-1003", "SKU-1018", "SKU-1022", "SKU-1027", "SKU-1031" })
        {
            if (items.First(i => i.Sku == sku).IsHazmat)
                stock.Add(new(sku, "Q-H", rng.Next(2, 12), 0, "Quarantine", Counted()));   // damaged hazardous goods never go in Q-1
            else
                stock.Add(new(sku, "Q-1", rng.Next(2, 30), 0, "Quarantine", Counted()));
        }
        // The anchor SKU, with exact known quantities.
        stock.Add(new(DemoAnchors.StockSku, "PICK-A-12", 40, 10, "Available", AsOfUtc.AddDays(-12)));
        stock.Add(new(DemoAnchors.StockSku, "BULK-B-03", 85, 0, "Available", AsOfUtc.AddDays(-12)));
        stock.Add(new(DemoAnchors.StockSku, "Q-1", DemoAnchors.StockQuarantined, 0, "Quarantine", AsOfUtc.AddDays(-12)));

        // ---- suppliers -------------------------------------------------------------------------------------------------
        var suppliers = SupplierNames.Select((n, i) => new SupplierRow(
            i + 1, n, "Approved", Math.Round(92m + (decimal)rng.NextDouble() * 7m, 1), Math.Round(97m + (decimal)rng.NextDouble() * 2.9m, 1))).ToList();
        suppliers[2] = suppliers[2] with { Status = "OnPlan", OtifPct = DemoAnchors.OnPlanSupplierOtif, AsnAccuracyPct = 94.0m };   // Cinder Cold Foods
        suppliers[3] = suppliers[3] with { Status = "Restricted", OtifPct = 78.5m, AsnAccuracyPct = 91.0m };                         // Delmar Plastics

        // ---- inbound shipments -----------------------------------------------------------------------------------------
        var inbound = new List<InboundShipmentRow>();
        var inboundLines = new List<InboundLineRow>();
        string[] asnStatuses = ["Received", "Received", "Received", "Receiving", "Scheduled", "Scheduled", "Arrived"];
        for (var n = 1; n <= 20; n++)
        {
            var asn = $"ASN-{50000 + n}";
            var supplierId = rng.Next(1, suppliers.Count + 1);
            var status = asnStatuses[rng.Next(asnStatuses.Length)];
            var daysFromNow = status == "Received" ? -rng.Next(1, 14) : status == "Scheduled" ? rng.Next(1, 10) : 0;
            var supplierIsChemical = SupplierNames[supplierId - 1] == "Brightwell Chemicals";

            var pool = supplierIsChemical ? items.Where(i => i.IsHazmat).ToList() : items.Where(i => !i.IsHazmat).ToList();
            var skus = pool.OrderBy(_ => rng.Next()).Take(rng.Next(2, 5)).ToList();

            // The anchor shipment owns dock R4 "right now", so no other arrived shipment may share it (a question about
            // "what is at dock R4?" must have exactly one answer).
            var dock = status == "Arrived" ? new[] { 1, 2, 3, 5, 6 }[rng.Next(5)] : rng.Next(1, 7);
            inbound.Add(new(asn, supplierId, AsOfUtc.Date.AddDays(daysFromNow), $"R{dock}", status));
            foreach (var s in skus)
            {
                var expected = rng.Next(20, 400);
                int? received = status == "Received" ? Math.Max(0, expected - (rng.Next(6) == 0 ? rng.Next(1, 15) : 0)) : null;
                inboundLines.Add(new(asn, s.Sku, expected, received));
            }
        }
        // The anchor shipment: at dock R4 today, from the chemicals supplier, all lines hazardous.
        var anchorIndex = inbound.FindIndex(a => a.AsnNumber == DemoAnchors.ArrivedAsn);
        inbound[anchorIndex] = new(DemoAnchors.ArrivedAsn, 2, AsOfUtc.Date, DemoAnchors.ArrivedAsnDock, "Arrived");
        inboundLines.RemoveAll(l => l.AsnNumber == DemoAnchors.ArrivedAsn);
        inboundLines.Add(new(DemoAnchors.ArrivedAsn, "SKU-1031", 180, null));
        inboundLines.Add(new(DemoAnchors.ArrivedAsn, "SKU-1035", 90, null));

        // ---- customers and orders --------------------------------------------------------------------------------------
        var customers = CustomerNames.Select((n, i) => new CustomerRow(i + 1, n)).ToList();
        var orders = new List<OrderRow>();
        var orderLines = new List<OrderLineRow>();
        string[] orderStatuses = ["Delivered", "Delivered", "Delivered", "Delivered", "Shipped", "Packed", "Picking"];
        var sellable = items.Where(i => !i.IsHazmat && !i.IsChilled).ToList();
        for (var n = 1; n <= 60; n++)
        {
            var number = $"ORD-{100200 + n}";
            var status = orderStatuses[rng.Next(orderStatuses.Length)];
            // Old orders are delivered; open orders are recent. Realistic enough to ask about, and never in the future.
            var ageDays = status switch { "Delivered" => rng.Next(12, 40), "Shipped" => rng.Next(2, 5), "Packed" => 1, _ => 0 };
            var orderedUtc = AsOfUtc.AddDays(-ageDays).AddHours(-rng.Next(1, 8));
            DateTime? shipped = status is "Delivered" or "Shipped" ? Cap(orderedUtc.AddDays(1).AddHours(rng.Next(0, 8))) : null;
            DateTime? delivered = status == "Delivered" ? Cap(shipped!.Value.AddDays(rng.Next(1, 4))) : null;
            orders.Add(new(number, rng.Next(1, customers.Count + 1), orderedUtc, status, shipped, delivered,
                shipped is null ? null : $"CRR-{80000 + rng.Next(0, 9999)}"));

            foreach (var s in sellable.OrderBy(_ => rng.Next()).Take(rng.Next(1, 4)))
            {
                var ordered = rng.Next(1, 40);
                orderLines.Add(new(number, s.Sku, ordered, status is "Delivered" or "Shipped" ? ordered : 0));
            }
        }
        // Anchor orders. Their dates are fixed so tests and evaluations can state them exactly.
        var shippedAt = AsOfUtc.AddDays(-1);
        orders[orders.FindIndex(o => o.OrderNumber == DemoAnchors.ShippedOrder)] =
            new(DemoAnchors.ShippedOrder, 5, shippedAt.AddHours(-30), "Shipped", shippedAt, null, DemoAnchors.ShippedOrderCarrierRef);
        orderLines.RemoveAll(l => l.OrderNumber == DemoAnchors.ShippedOrder);
        orderLines.Add(new(DemoAnchors.ShippedOrder, "SKU-1004", 12, 12));
        orderLines.Add(new(DemoAnchors.ShippedOrder, "SKU-1022", 6, 6));

        orders[orders.FindIndex(o => o.OrderNumber == DemoAnchors.ShortOrder)] =
            new(DemoAnchors.ShortOrder, 8, shippedAt.AddHours(-26), "Short", shippedAt.AddHours(-2), null, "CRR-88240");
        orderLines.RemoveAll(l => l.OrderNumber == DemoAnchors.ShortOrder);
        orderLines.Add(new(DemoAnchors.ShortOrder, "SKU-1008", 30, 30));
        orderLines.Add(new(DemoAnchors.ShortOrder, "SKU-1011", 20, 14));   // short by 6

        // ---- returns: only against delivered orders, inside the 30-day window -------------------------------------------
        var returns = new List<ReturnRow>();
        var delivered2 = orders.Where(o => o.Status == "Delivered" && o.OrderNumber != DemoAnchors.ShippedOrder).Take(14).ToList();
        string[] reasons = ["WRONG", "DEFECT", "TRANSIT", "OVER"];
        for (var n = 0; n < delivered2.Count; n++)
        {
            var o = delivered2[n];
            var status = n switch { < 4 => "Credited", < 7 => "Inspected", < 10 => "Received", < 13 => "Authorised", _ => "Refused" };
            DateTime? received = status is "Credited" or "Inspected" or "Received" ? Cap(o.DeliveredUtc!.Value.AddDays(rng.Next(2, 6))) : null;
            returns.Add(new($"RMA-{7001 + n}", o.OrderNumber, reasons[rng.Next(reasons.Length)], status,
                status is "Credited" or "Inspected" ? "AB"[rng.Next(2)].ToString() : null, received,
                status == "Credited" ? Cap(received!.Value.AddDays(rng.Next(3, 7))) : null));
        }
        returns[2] = returns[2] with { Rma = DemoAnchors.ReceivedRma, Status = "Received", Grade = null, CreditNoteUtc = null, ReceivedUtc = AsOfUtc.AddDays(-1) };
        returns[4] = returns[4] with { Rma = DemoAnchors.GradeCRma, Status = "Inspected", Grade = "C", CreditNoteUtc = null, ReceivedUtc = AsOfUtc.AddDays(-3) };

        return new DemoDataSet(items, locations, stock, suppliers, inbound, inboundLines, customers, orders, orderLines, returns);
    }
}
