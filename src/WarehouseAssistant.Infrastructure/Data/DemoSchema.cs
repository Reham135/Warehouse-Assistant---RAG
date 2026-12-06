namespace WarehouseAssistant.Infrastructure.Data;

/// <summary>
/// T-SQL for the demo warehouse database. One statement per entry, because CREATE SCHEMA must be alone in its batch.
/// Business rules live in CHECK constraints so the database itself refuses nonsense (negative stock, shipping more than
/// was ordered, a status the system does not know). The vocabulary matches the policy documents on purpose: return reason
/// codes WRONG/DEFECT/TRANSIT/OVER, quarantine cage Q-1, hazmat store HZ-1, dock doors R1..R6 and D1..D8.
/// </summary>
public static class DemoSchema
{
    public static readonly IReadOnlyList<string> Statements =
    [
        "CREATE SCHEMA wms",

        // Proves this database was created by this project, so a reset can never drop someone else's database.
        // Complete = 0 while building, 1 when the seed finished.
        """
        CREATE TABLE dbo.DemoMarker (
            Name        nvarchar(60)  NOT NULL PRIMARY KEY,
            SeedVersion int           NOT NULL,
            SeedHash    nvarchar(64)  NOT NULL,
            Complete    bit           NOT NULL,
            CreatedUtc  datetime2     NOT NULL)
        """,

        """
        CREATE TABLE wms.Items (
            Sku          nvarchar(20)  NOT NULL PRIMARY KEY,
            Description  nvarchar(120) NOT NULL,
            Category     nvarchar(40)  NOT NULL,
            UnitCost     decimal(10,2) NOT NULL CHECK (UnitCost >= 0),
            IsHazmat     bit           NOT NULL,
            IsChilled    bit           NOT NULL,
            ReorderPoint int           NOT NULL CHECK (ReorderPoint >= 0))
        """,

        """
        CREATE TABLE wms.Locations (
            LocationCode nvarchar(20) NOT NULL PRIMARY KEY,
            Zone         nvarchar(10) NOT NULL,
            Kind         nvarchar(30) NOT NULL)
        """,

        """
        CREATE TABLE wms.StockLevels (
            Sku            nvarchar(20) NOT NULL REFERENCES wms.Items(Sku),
            LocationCode   nvarchar(20) NOT NULL REFERENCES wms.Locations(LocationCode),
            QtyOnHand      int          NOT NULL CHECK (QtyOnHand >= 0),
            QtyAllocated   int          NOT NULL CHECK (QtyAllocated >= 0),
            Status         nvarchar(12) NOT NULL CHECK (Status IN ('Available','Quarantine','Hold')),
            LastCountedUtc datetime2    NULL,
            CONSTRAINT PK_StockLevels PRIMARY KEY (Sku, LocationCode),
            CONSTRAINT CK_StockLevels_Allocated CHECK (QtyAllocated <= QtyOnHand))
        """,
        "CREATE INDEX IX_StockLevels_Location ON wms.StockLevels(LocationCode)",

        """
        CREATE TABLE wms.Suppliers (
            SupplierId     int           NOT NULL PRIMARY KEY,
            Name           nvarchar(80)  NOT NULL,
            Status         nvarchar(12)  NOT NULL CHECK (Status IN ('Approved','OnPlan','Restricted')),
            OtifPct        decimal(5,2)  NOT NULL CHECK (OtifPct BETWEEN 0 AND 100),
            AsnAccuracyPct decimal(5,2)  NOT NULL CHECK (AsnAccuracyPct BETWEEN 0 AND 100))
        """,

        """
        CREATE TABLE wms.InboundShipments (
            AsnNumber    nvarchar(20) NOT NULL PRIMARY KEY,
            SupplierId   int          NOT NULL REFERENCES wms.Suppliers(SupplierId),
            ExpectedDate date         NOT NULL,
            DockDoor     nvarchar(4)  NOT NULL,
            Status       nvarchar(12) NOT NULL CHECK (Status IN ('Scheduled','Arrived','Receiving','Received','Rejected')))
        """,
        "CREATE INDEX IX_InboundShipments_Supplier ON wms.InboundShipments(SupplierId)",

        """
        CREATE TABLE wms.InboundLines (
            AsnNumber   nvarchar(20) NOT NULL REFERENCES wms.InboundShipments(AsnNumber),
            Sku         nvarchar(20) NOT NULL REFERENCES wms.Items(Sku),
            QtyExpected int          NOT NULL CHECK (QtyExpected >= 0),
            QtyReceived int          NULL CHECK (QtyReceived >= 0),
            CONSTRAINT PK_InboundLines PRIMARY KEY (AsnNumber, Sku))
        """,

        // Customers are companies, never people: no personal names, emails or phone numbers are stored anywhere.
        """
        CREATE TABLE wms.Customers (
            CustomerId int          NOT NULL PRIMARY KEY,
            Name       nvarchar(80) NOT NULL)
        """,

        """
        CREATE TABLE wms.Orders (
            OrderNumber  nvarchar(20) NOT NULL PRIMARY KEY,
            CustomerId   int          NOT NULL REFERENCES wms.Customers(CustomerId),
            OrderedUtc   datetime2    NOT NULL,
            Status       nvarchar(12) NOT NULL CHECK (Status IN ('Picking','Packed','Shipped','Delivered','Short')),
            ShippedUtc   datetime2    NULL,
            DeliveredUtc datetime2    NULL,
            CarrierRef   nvarchar(20) NULL)
        """,
        "CREATE INDEX IX_Orders_Customer ON wms.Orders(CustomerId)",
        "CREATE INDEX IX_Orders_Status ON wms.Orders(Status)",

        """
        CREATE TABLE wms.OrderLines (
            OrderNumber nvarchar(20) NOT NULL REFERENCES wms.Orders(OrderNumber),
            Sku         nvarchar(20) NOT NULL REFERENCES wms.Items(Sku),
            QtyOrdered  int          NOT NULL CHECK (QtyOrdered > 0),
            QtyShipped  int          NOT NULL CHECK (QtyShipped >= 0),
            CONSTRAINT PK_OrderLines PRIMARY KEY (OrderNumber, Sku),
            CONSTRAINT CK_OrderLines_Shipped CHECK (QtyShipped <= QtyOrdered))
        """,

        """
        CREATE TABLE wms.Returns (
            Rma            nvarchar(20) NOT NULL PRIMARY KEY,
            OrderNumber    nvarchar(20) NOT NULL REFERENCES wms.Orders(OrderNumber),
            ReasonCode     nvarchar(10) NOT NULL CHECK (ReasonCode IN ('WRONG','DEFECT','TRANSIT','OVER')),
            Status         nvarchar(12) NOT NULL CHECK (Status IN ('Authorised','Received','Inspected','Credited','Refused')),
            Grade          char(1)      NULL CHECK (Grade IN ('A','B','C')),
            ReceivedUtc    datetime2    NULL,
            CreditNoteUtc  datetime2    NULL)
        """,
        "CREATE INDEX IX_Returns_Order ON wms.Returns(OrderNumber)",

        // The identity the Phase 2 tools run as: reads only. A user WITHOUT a login cannot be connected as; it can only be
        // impersonated (EXECUTE AS USER), so it adds no server-level principal. It is defence in depth against our own bugs,
        // not a boundary against a connection that is itself a sysadmin: that one could REVERT. See ReadOnlyConnection.
        "CREATE USER tool_reader WITHOUT LOGIN",
        "ALTER ROLE db_datareader ADD MEMBER tool_reader",
        "DENY SELECT ON dbo.DemoMarker TO tool_reader",
        "DENY INSERT, UPDATE, DELETE, ALTER, REFERENCES ON SCHEMA::wms TO tool_reader",
    ];

    /// <summary>Insert order for bulk loading: parents before children.</summary>
    public static readonly IReadOnlyList<string> TableLoadOrder =
    [
        "wms.Items", "wms.Locations", "wms.StockLevels", "wms.Suppliers", "wms.InboundShipments", "wms.InboundLines",
        "wms.Customers", "wms.Orders", "wms.OrderLines", "wms.Returns",
    ];
}
