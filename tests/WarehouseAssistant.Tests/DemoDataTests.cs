using System.Text.Json;
using WarehouseAssistant.Infrastructure.Data;
using WarehouseAssistant.Infrastructure.Privacy;

namespace WarehouseAssistant.Tests;

/// <summary>
/// The demo dataset is the ground truth for every Phase 2 evaluation, so it is tested like code: deterministic, internally
/// consistent, consistent with the policy documents, and free of anything that looks like personal data.
/// </summary>
public class DemoDataTests
{
    private static readonly DemoDataSet D = DemoData.Generate();

    [Fact]
    public void Generation_is_deterministic()
    {
        var a = JsonSerializer.Serialize(DemoData.Generate());
        var b = JsonSerializer.Serialize(DemoData.Generate());
        Assert.Equal(a, b);
    }

    [Fact]
    public void The_dataset_has_the_expected_shape()
    {
        Assert.Equal(46, D.Items.Count);
        Assert.Equal(8, D.Suppliers.Count);
        Assert.Equal(12, D.Customers.Count);
        Assert.Equal(20, D.InboundShipments.Count);
        Assert.Equal(60, D.Orders.Count);
        Assert.Equal(14, D.Returns.Count);
        Assert.InRange(D.StockLevels.Count, 60, 200);
        Assert.Contains(D.Items, i => i.Sku == "SKU-1042");
    }

    [Fact]
    public void Primary_keys_are_unique()
    {
        Assert.Equal(D.Items.Count, D.Items.Select(i => i.Sku).Distinct().Count());
        Assert.Equal(D.Locations.Count, D.Locations.Select(l => l.LocationCode).Distinct().Count());
        Assert.Equal(D.StockLevels.Count, D.StockLevels.Select(s => (s.Sku, s.LocationCode)).Distinct().Count());
        Assert.Equal(D.InboundShipments.Count, D.InboundShipments.Select(s => s.AsnNumber).Distinct().Count());
        Assert.Equal(D.InboundLines.Count, D.InboundLines.Select(l => (l.AsnNumber, l.Sku)).Distinct().Count());
        Assert.Equal(D.Orders.Count, D.Orders.Select(o => o.OrderNumber).Distinct().Count());
        Assert.Equal(D.OrderLines.Count, D.OrderLines.Select(l => (l.OrderNumber, l.Sku)).Distinct().Count());
        Assert.Equal(D.Returns.Count, D.Returns.Select(r => r.Rma).Distinct().Count());
    }

    [Fact]
    public void Every_foreign_key_points_at_a_real_row()
    {
        var skus = D.Items.Select(i => i.Sku).ToHashSet();
        var locs = D.Locations.Select(l => l.LocationCode).ToHashSet();
        var asns = D.InboundShipments.Select(s => s.AsnNumber).ToHashSet();
        var orders = D.Orders.Select(o => o.OrderNumber).ToHashSet();

        Assert.All(D.StockLevels, s => { Assert.Contains(s.Sku, skus); Assert.Contains(s.LocationCode, locs); });
        Assert.All(D.InboundShipments, s => Assert.Contains(D.Suppliers, x => x.SupplierId == s.SupplierId));
        Assert.All(D.InboundLines, l => { Assert.Contains(l.AsnNumber, asns); Assert.Contains(l.Sku, skus); });
        Assert.All(D.Orders, o => Assert.Contains(D.Customers, c => c.CustomerId == o.CustomerId));
        Assert.All(D.OrderLines, l => { Assert.Contains(l.OrderNumber, orders); Assert.Contains(l.Sku, skus); });
        Assert.All(D.Returns, r => Assert.Contains(r.OrderNumber, orders));
    }

    [Fact]
    public void Quantities_are_consistent()
    {
        Assert.All(D.StockLevels, s =>
        {
            Assert.True(s.QtyOnHand >= 0, s.Sku);
            Assert.InRange(s.QtyAllocated, 0, s.QtyOnHand);
        });
        Assert.All(D.OrderLines, l => { Assert.True(l.QtyOrdered > 0); Assert.InRange(l.QtyShipped, 0, l.QtyOrdered); });
    }

    // ---- consistency with the policy documents (so mixed document + data questions are coherent) ----------------------

    [Fact]
    public void Hazardous_goods_are_only_in_the_hazmat_store_or_hazmat_quarantine_never_in_the_general_cage()
    {
        var hazmat = D.Items.Where(i => i.IsHazmat).Select(i => i.Sku).ToHashSet();
        Assert.NotEmpty(hazmat);
        Assert.All(D.StockLevels.Where(s => hazmat.Contains(s.Sku)),
            s => Assert.True(s.LocationCode is "HZ-1" or "Q-H", $"{s.Sku} is hazardous but stored in {s.LocationCode}"));
    }

    [Fact]
    public void Chilled_goods_are_only_in_the_cold_room()
    {
        var chilled = D.Items.Where(i => i.IsChilled).Select(i => i.Sku).ToHashSet();
        Assert.NotEmpty(chilled);
        Assert.All(D.StockLevels.Where(s => chilled.Contains(s.Sku)),
            s => Assert.StartsWith("COLD-", s.LocationCode));
    }

    [Fact]
    public void Quarantined_stock_lives_only_in_quarantine_locations_and_sellable_stock_never_does()
    {
        Assert.All(D.StockLevels.Where(s => s.Status == "Quarantine"), s => Assert.True(s.LocationCode is "Q-1" or "Q-H"));
        Assert.All(D.StockLevels.Where(s => s.LocationCode is "Q-1" or "Q-H"), s => Assert.Equal("Quarantine", s.Status));
        Assert.All(D.StockLevels.Where(s => s.Status == "Quarantine"), s => Assert.Equal(0, s.QtyAllocated));
    }

    [Fact]
    public void The_aerosol_total_respects_the_documented_2000_unit_store_cap()
    {
        var aerosols = D.Items.Where(i => i.Description.StartsWith("Aerosol")).Select(i => i.Sku).ToHashSet();
        var total = D.StockLevels.Where(s => aerosols.Contains(s.Sku) && s.LocationCode == "HZ-1").Sum(s => s.QtyOnHand);
        Assert.InRange(total, 1, 2000);
    }

    [Fact]
    public void Return_reason_codes_and_windows_follow_the_returns_procedure()
    {
        var orders = D.Orders.ToDictionary(o => o.OrderNumber);
        Assert.All(D.Returns, r =>
        {
            Assert.Contains(r.ReasonCode, new[] { "WRONG", "DEFECT", "TRANSIT", "OVER" });
            var order = orders[r.OrderNumber];
            Assert.Equal("Delivered", order.Status);                              // you can only return what was delivered
            if (r.ReceivedUtc is { } received)
            {
                Assert.True(received >= order.DeliveredUtc, $"{r.Rma} received before delivery");
                Assert.True((received - order.DeliveredUtc!.Value).TotalDays <= 30, $"{r.Rma} outside the 30-day window");
            }
            if (r.Status is "Credited" or "Inspected") Assert.NotNull(r.Grade);
        });
    }

    [Fact]
    public void Nothing_is_dated_after_the_as_of_date()
    {
        var dates = new List<DateTime?>();
        dates.AddRange(D.StockLevels.Select(s => s.LastCountedUtc));
        dates.AddRange(D.Orders.SelectMany(o => new DateTime?[] { o.OrderedUtc, o.ShippedUtc, o.DeliveredUtc }));
        dates.AddRange(D.Returns.SelectMany(r => new[] { r.ReceivedUtc, r.CreditNoteUtc }));
        Assert.All(dates.Where(d => d is not null), d => Assert.True(d <= DemoData.AsOfUtc, $"{d:u} is after {DemoData.AsOfUtc:u}"));
    }

    [Fact]
    public void Order_dates_are_in_a_sensible_order()
    {
        Assert.All(D.Orders, o =>
        {
            if (o.ShippedUtc is { } s) Assert.True(s >= o.OrderedUtc, o.OrderNumber);
            if (o.DeliveredUtc is { } d) Assert.True(d >= o.ShippedUtc, o.OrderNumber);
        });
    }

    // ---- the anchors: exact, known values ------------------------------------------------------------------------------

    [Fact]
    public void The_anchor_sku_has_the_documented_quantities()
    {
        var rows = D.StockLevels.Where(s => s.Sku == DemoAnchors.StockSku).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(DemoAnchors.StockTotalOnHand, rows.Sum(r => r.QtyOnHand));
        Assert.Equal(DemoAnchors.StockQuarantined, rows.Where(r => r.Status == "Quarantine").Sum(r => r.QtyOnHand));
        Assert.Equal(DemoAnchors.StockAllocated, rows.Sum(r => r.QtyAllocated));
        Assert.Equal(DemoAnchors.StockAvailableToPromise,
            rows.Where(r => r.Status == "Available").Sum(r => r.QtyOnHand) - rows.Sum(r => r.QtyAllocated));
    }

    [Fact]
    public void The_anchor_orders_shipments_returns_and_supplier_have_the_documented_values()
    {
        var shipped = D.Orders.Single(o => o.OrderNumber == DemoAnchors.ShippedOrder);
        Assert.Equal("Shipped", shipped.Status);
        Assert.Equal(DemoAnchors.ShippedOrderCarrierRef, shipped.CarrierRef);

        var @short = D.Orders.Single(o => o.OrderNumber == DemoAnchors.ShortOrder);
        Assert.Equal("Short", @short.Status);
        Assert.Contains(D.OrderLines, l => l.OrderNumber == DemoAnchors.ShortOrder && l.QtyShipped < l.QtyOrdered);

        var asn = D.InboundShipments.Single(a => a.AsnNumber == DemoAnchors.ArrivedAsn);
        Assert.Equal("Arrived", asn.Status);
        Assert.Equal(DemoAnchors.ArrivedAsnDock, asn.DockDoor);
        var hazmat = D.Items.Where(i => i.IsHazmat).Select(i => i.Sku).ToHashSet();
        Assert.All(D.InboundLines.Where(l => l.AsnNumber == DemoAnchors.ArrivedAsn), l => Assert.Contains(l.Sku, hazmat));

        Assert.Equal("Received", D.Returns.Single(r => r.Rma == DemoAnchors.ReceivedRma).Status);
        var gradeC = D.Returns.Single(r => r.Rma == DemoAnchors.GradeCRma);
        Assert.Equal(("Inspected", "C"), (gradeC.Status, gradeC.Grade));

        var supplier = D.Suppliers.Single(s => s.Name == DemoAnchors.OnPlanSupplier);
        Assert.Equal(("OnPlan", DemoAnchors.OnPlanSupplierOtif), (supplier.Status, supplier.OtifPct));
    }

    [Fact]
    public void Exactly_one_arrived_shipment_is_at_the_anchor_dock_today()
    {
        Assert.Single(D.InboundShipments, a => a.Status == "Arrived" && a.DockDoor == DemoAnchors.ArrivedAsnDock && a.ExpectedDate == DemoData.AsOfUtc.Date);
    }

    // ---- privacy: the dataset must not contain anything that looks like personal data ------------------------------------

    [Fact]
    public void No_generated_text_looks_like_personal_data()
    {
        var redactor = new RegexPiiRedactor();
        var strings = new List<string>();
        void Collect<T>(IEnumerable<T> rows) => strings.AddRange(rows.SelectMany(r =>
            typeof(T).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => (string?)p.GetValue(r) ?? "")));
        Collect(D.Items); Collect(D.Locations); Collect(D.StockLevels); Collect(D.Suppliers); Collect(D.InboundShipments);
        Collect(D.InboundLines); Collect(D.Customers); Collect(D.Orders); Collect(D.OrderLines); Collect(D.Returns);

        Assert.NotEmpty(strings);
        foreach (var s in strings.Distinct())
            Assert.True(redactor.Redact(s).Total == 0, $"'{s}' looks like personal data");
        Assert.DoesNotContain(strings, s => s.Contains('@'));
    }
}
