using Microsoft.Data.SqlClient;
using WarehouseAssistant.Infrastructure.Data;

namespace WarehouseAssistant.Tests;

/// <summary>Where the SQL Server tests run. Override with ConnectionStrings__WarehouseTestServer; default is local Express.</summary>
public static class TestSql
{
    private const string DefaultServer = @"Server=.\SQLEXPRESS;Database=master;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=5";

    public static readonly string ServerConnection =
        Environment.GetEnvironmentVariable("ConnectionStrings__WarehouseTestServer") ?? DefaultServer;

    public static readonly bool Available = DemoDatabase.CanConnectAsync(ServerConnection).GetAwaiter().GetResult();

    public static string ConnectionFor(string database) =>
        new SqlConnectionStringBuilder(ServerConnection) { InitialCatalog = database }.ConnectionString;
}

/// <summary>Skipped (not failed) when no SQL Server is reachable, so the suite still passes on machines without one.</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!TestSql.Available) Skip = "SQL Server is not reachable (set ConnectionStrings__WarehouseTestServer or start SQL Server Express).";
    }
}

/// <summary>A uniquely named throwaway database. Only names starting KestrelBayWms_test_ are ever created or dropped here.</summary>
public sealed class TempDb : IAsyncDisposable
{
    public string Name { get; } = "KestrelBayWms_test_" + Guid.NewGuid().ToString("N")[..8];
    public string Connection => TestSql.ConnectionFor(Name);

    public static async Task ExecuteAsync(string sql, string? database = null)
    {
        await using var c = new SqlConnection(database is null ? TestSql.ServerConnection : TestSql.ConnectionFor(database));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new SqlConnection(Connection);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }

    public async ValueTask DisposeAsync()
    {
        if (!Name.StartsWith("KestrelBayWms_test_", StringComparison.Ordinal)) throw new InvalidOperationException("Refusing to drop a non-test database.");
        // Direct drop, not DemoDatabase.DropAsync: a test may deliberately leave a database without the marker.
        await ExecuteAsync($"IF DB_ID('{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END");
    }
}

public class DemoDatabaseNameGuardTests
{
    [Theory]
    [InlineData("master")]
    [InlineData("JiraCloneDb")]
    [InlineData("EmployeeLeaveDb")]
    [InlineData("kestrelbaywms")]          // case matters: the guard is deliberately strict
    [InlineData("MyKestrelBayWms")]        // must START with the prefix
    [InlineData("KestrelBayWms; DROP DATABASE master")]
    [InlineData("")]
    public void Any_database_name_that_is_not_ours_is_refused_before_any_connection_is_made(string name)
    {
        var cs = $"Server=.;Database={name};Integrated Security=True";
        // Builder-hostile names may fail while parsing instead; either way nothing may be accepted.
        Assert.ThrowsAny<Exception>(() => DemoDatabase.DatabaseNameOf(cs));
    }

    [Theory]
    [InlineData("KestrelBayWms")]
    [InlineData("KestrelBayWms_test_ab12cd34")]
    public void Our_names_are_accepted(string name) =>
        Assert.Equal(name, DemoDatabase.DatabaseNameOf($"Server=.;Database={name};Integrated Security=True"));
}

public class DemoDatabaseTests
{
    [SqlServerFact]
    public async Task Create_builds_the_schema_and_seeds_every_table_with_the_generated_rows()
    {
        await using var db = new TempDb();

        var outcome = await DemoDatabase.CreateAsync(db.Connection);
        var status = await DemoDatabase.GetStatusAsync(db.Connection);

        Assert.Equal(CreateOutcome.Created, outcome);
        Assert.True(status.Exists && status.HasMarker && status.Complete);
        Assert.Equal(DemoData.SeedVersion, status.SeedVersion);
        var d = DemoData.Generate();
        Assert.Equal(d.Items.Count, status.RowCounts["wms.Items"]);
        Assert.Equal(d.Locations.Count, status.RowCounts["wms.Locations"]);
        Assert.Equal(d.StockLevels.Count, status.RowCounts["wms.StockLevels"]);
        Assert.Equal(d.Suppliers.Count, status.RowCounts["wms.Suppliers"]);
        Assert.Equal(d.InboundShipments.Count, status.RowCounts["wms.InboundShipments"]);
        Assert.Equal(d.InboundLines.Count, status.RowCounts["wms.InboundLines"]);
        Assert.Equal(d.Customers.Count, status.RowCounts["wms.Customers"]);
        Assert.Equal(d.Orders.Count, status.RowCounts["wms.Orders"]);
        Assert.Equal(d.OrderLines.Count, status.RowCounts["wms.OrderLines"]);
        Assert.Equal(d.Returns.Count, status.RowCounts["wms.Returns"]);
    }

    [SqlServerFact]
    public async Task Create_is_idempotent()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);
        await TempDb.ExecuteAsync("UPDATE wms.StockLevels SET QtyOnHand = QtyOnHand WHERE Sku = 'SKU-1042'", db.Name);   // a no-op write

        var second = await DemoDatabase.CreateAsync(db.Connection);

        Assert.Equal(CreateOutcome.AlreadyPresent, second);
    }

    [SqlServerFact]
    public async Task The_anchor_values_are_what_SQL_returns_not_just_what_the_generator_holds()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);

        Assert.Equal(DemoAnchors.StockTotalOnHand, await db.ScalarAsync<int>("SELECT SUM(QtyOnHand) FROM wms.StockLevels WHERE Sku = 'SKU-1042'"));
        Assert.Equal(DemoAnchors.StockQuarantined, await db.ScalarAsync<int>("SELECT SUM(QtyOnHand) FROM wms.StockLevels WHERE Sku = 'SKU-1042' AND Status = 'Quarantine'"));
        Assert.Equal(DemoAnchors.StockAvailableToPromise,
            await db.ScalarAsync<int>("SELECT SUM(CASE WHEN Status = 'Available' THEN QtyOnHand ELSE 0 END) - SUM(QtyAllocated) FROM wms.StockLevels WHERE Sku = 'SKU-1042'"));
        Assert.Equal(DemoAnchors.ShippedOrderCarrierRef, await db.ScalarAsync<string>($"SELECT CarrierRef FROM wms.Orders WHERE OrderNumber = '{DemoAnchors.ShippedOrder}'"));
        Assert.Equal(DemoAnchors.ArrivedAsnDock, await db.ScalarAsync<string>($"SELECT DockDoor FROM wms.InboundShipments WHERE AsnNumber = '{DemoAnchors.ArrivedAsn}'"));
        Assert.Equal("C", await db.ScalarAsync<string>($"SELECT Grade FROM wms.Returns WHERE Rma = '{DemoAnchors.GradeCRma}'"));
        Assert.Equal(DemoAnchors.OnPlanSupplierOtif, await db.ScalarAsync<decimal>($"SELECT OtifPct FROM wms.Suppliers WHERE Name = '{DemoAnchors.OnPlanSupplier}'"));
    }

    [SqlServerFact]
    public async Task The_database_itself_refuses_nonsense()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);

        // Negative stock, allocating more than is on hand, shipping more than was ordered, an unknown status, a missing parent.
        await Assert.ThrowsAsync<SqlException>(() => TempDb.ExecuteAsync("UPDATE wms.StockLevels SET QtyOnHand = -1 WHERE Sku = 'SKU-1042' AND LocationCode = 'Q-1'", db.Name));
        await Assert.ThrowsAsync<SqlException>(() => TempDb.ExecuteAsync("UPDATE wms.StockLevels SET QtyAllocated = QtyOnHand + 1 WHERE Sku = 'SKU-1042' AND LocationCode = 'Q-1'", db.Name));
        await Assert.ThrowsAsync<SqlException>(() => TempDb.ExecuteAsync("UPDATE wms.OrderLines SET QtyShipped = QtyOrdered + 1 WHERE OrderNumber = 'ORD-100245'", db.Name));
        await Assert.ThrowsAsync<SqlException>(() => TempDb.ExecuteAsync("UPDATE wms.Orders SET Status = 'Teleported' WHERE OrderNumber = 'ORD-100245'", db.Name));
        await Assert.ThrowsAsync<SqlException>(() => TempDb.ExecuteAsync("INSERT wms.StockLevels VALUES ('SKU-NOPE', 'Q-1', 1, 0, 'Available', NULL)", db.Name));
    }

    [SqlServerFact]
    public async Task Reset_rebuilds_the_database_discarding_changes()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);
        await TempDb.ExecuteAsync("UPDATE wms.StockLevels SET QtyOnHand = 999 WHERE Sku = 'SKU-1042' AND LocationCode = 'BULK-B-03'", db.Name);

        await DemoDatabase.ResetAsync(db.Connection);

        Assert.Equal(DemoAnchors.StockTotalOnHand, await db.ScalarAsync<int>("SELECT SUM(QtyOnHand) FROM wms.StockLevels WHERE Sku = 'SKU-1042'"));
    }

    [SqlServerFact]
    public async Task Status_of_a_database_that_does_not_exist_is_reported_not_created()
    {
        await using var db = new TempDb();

        var status = await DemoDatabase.GetStatusAsync(db.Connection);

        Assert.False(status.Exists);
        Assert.Equal(0, await TestSqlCount($"SELECT COUNT(*) FROM sys.databases WHERE name = '{db.Name}'"));   // and asking did not create it
    }

    // ---- safety: this runs against a developer's real server ----------------------------------------------------------

    [SqlServerFact]
    public async Task A_foreign_database_with_tables_is_never_modified_dropped_or_reset()
    {
        await using var db = new TempDb();
        await TempDb.ExecuteAsync($"CREATE DATABASE [{db.Name}]");
        await TempDb.ExecuteAsync("CREATE TABLE dbo.Precious (Id int); INSERT dbo.Precious VALUES (42);", db.Name);   // someone else's data, no marker

        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAsync(db.Connection));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.DropAsync(db.Connection));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.ResetAsync(db.Connection));

        Assert.Equal(42, await db.ScalarAsync<int>("SELECT Id FROM dbo.Precious"));                  // untouched
        Assert.Equal(0, await db.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'DemoMarker'"));   // nothing added
    }

    [SqlServerFact]
    public async Task An_existing_empty_database_without_the_marker_can_be_seeded()
    {
        await using var db = new TempDb();
        await TempDb.ExecuteAsync($"CREATE DATABASE [{db.Name}]");

        Assert.Equal(CreateOutcome.Created, await DemoDatabase.CreateAsync(db.Connection));
    }

    [SqlServerFact]
    public async Task A_half_built_database_is_flagged_and_can_be_reset()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);
        await TempDb.ExecuteAsync("UPDATE dbo.DemoMarker SET Complete = 0", db.Name);   // simulate a crash mid-seed

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAsync(db.Connection));
        Assert.Contains("--reset", ex.Message);

        await DemoDatabase.ResetAsync(db.Connection);
        Assert.True((await DemoDatabase.GetStatusAsync(db.Connection)).Complete);
    }

    private static async Task<int> TestSqlCount(string sql)
    {
        await using var c = new SqlConnection(TestSql.ServerConnection);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
}

/// <summary>
/// Code and data must never silently drift apart. A live run once found a database that had been seeded by an older build
/// (two shipments "Arrived" at the same dock) while every unit test, which used the new code, passed.
/// </summary>
public class DemoDatabaseStalenessTests
{
    [Fact]
    public void The_data_fingerprint_is_stable_for_identical_data_and_changes_when_data_changes()
    {
        var a = DemoData.ComputeHash(DemoData.Generate());
        var b = DemoData.ComputeHash(DemoData.Generate());
        var changed = DemoData.Generate();
        var tweaked = changed with { Items = changed.Items.Select((i, n) => n == 0 ? i with { UnitCost = i.UnitCost + 0.01m } : i).ToList() };

        Assert.Equal(a, b);
        Assert.NotEqual(a, DemoData.ComputeHash(tweaked));
        Assert.Equal(64, a.Length);
    }

    [SqlServerFact]
    public async Task A_fresh_database_is_reported_as_current()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);

        Assert.True((await DemoDatabase.GetStatusAsync(db.Connection)).IsCurrent);
    }

    [SqlServerFact]
    public async Task A_database_seeded_with_different_data_is_flagged_stale_and_create_refuses_to_pretend_it_is_fine()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);
        await TempDb.ExecuteAsync("UPDATE dbo.DemoMarker SET SeedHash = 'seeded-by-an-older-build'", db.Name);   // simulate drift

        Assert.False((await DemoDatabase.GetStatusAsync(db.Connection)).IsCurrent);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAsync(db.Connection));
        Assert.Contains("--reset", ex.Message);

        await DemoDatabase.ResetAsync(db.Connection);                                // and reset repairs it
        Assert.True((await DemoDatabase.GetStatusAsync(db.Connection)).IsCurrent);
    }

    [SqlServerFact]
    public async Task A_marker_written_by_older_code_without_a_hash_column_is_stale_not_an_error_and_can_be_reset()
    {
        await using var db = new TempDb();
        await DemoDatabase.CreateAsync(db.Connection);
        await TempDb.ExecuteAsync("ALTER TABLE dbo.DemoMarker DROP COLUMN SeedHash", db.Name);   // the shape the first version produced

        var status = await DemoDatabase.GetStatusAsync(db.Connection);
        Assert.True(status.HasMarker && status.Complete);
        Assert.False(status.IsCurrent);

        await DemoDatabase.ResetAsync(db.Connection);
        Assert.True((await DemoDatabase.GetStatusAsync(db.Connection)).IsCurrent);
    }
}

/// <summary>
/// The least-privilege login the containerised API connects as. It must be able to do exactly one thing: impersonate the
/// read-only tool user. Tested by acting AS the login from an admin connection (SQL logins cannot always connect on a
/// Windows-only SQL Server Express). Test logins are named wms_test_* and always dropped.
/// </summary>
public sealed class AgentLoginTests(SeededDatabase db) : IClassFixture<SeededDatabase>
{
    private const string StrongPassword = "Tst-Pa55word-" + "x9Zq!7";

    private static string NewLogin() => "wms_test_" + Guid.NewGuid().ToString("N")[..8];

    private static async Task<T> AsLoginAsync<T>(string connection, string login, string sql, string? thenUser = null)
    {
        await using var c = new SqlConnection(connection);
        await c.OpenAsync();
        var batch = $"EXECUTE AS LOGIN = N'{login}';" + (thenUser is null ? "" : $"EXECUTE AS USER = N'{thenUser}';") + sql;
        try
        {
            await using var cmd = new SqlCommand(batch, c);
            return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
        }
        finally
        {
            await using var revert = new SqlCommand("WHILE (SELECT COUNT(*) FROM sys.login_token) > 0 AND ORIGINAL_LOGIN() <> SUSER_SNAME() REVERT;", c);
            try { await revert.ExecuteNonQueryAsync(); } catch (SqlException) { /* nothing left to revert */ }
        }
    }

    [Theory]
    [InlineData("sa")]
    [InlineData("wms_Upper")]
    [InlineData("wms_x]; DROP LOGIN sa; --")]
    [InlineData("")]
    [InlineData("tool_reader")]
    public async Task Names_that_could_alter_other_logins_or_inject_SQL_are_refused_before_any_connection(string login)
    {
        var cs = "Server=tcp:127.0.0.1,1;Database=KestrelBayWms_test_x;Connect Timeout=1";   // unreachable: validation must come first
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAgentLoginAsync(cs, login, StrongPassword));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("elevenchars")]
    public async Task A_short_password_is_refused_before_any_connection(string password)
    {
        var cs = "Server=tcp:127.0.0.1,1;Database=KestrelBayWms_test_x;Connect Timeout=1";
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAgentLoginAsync(cs, "wms_test_ok", password));
    }

    [Fact]
    public async Task Only_databases_named_for_this_project_are_touched()
    {
        var cs = "Server=tcp:127.0.0.1,1;Database=master;Connect Timeout=1";
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAgentLoginAsync(cs, "wms_test_ok", StrongPassword));
    }

    [SqlServerFact]
    public async Task A_database_that_is_not_ours_or_does_not_exist_gets_no_login()
    {
        var missing = TestSql.ConnectionFor("KestrelBayWms_test_missing" + Guid.NewGuid().ToString("N")[..6]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDatabase.CreateAgentLoginAsync(missing, NewLogin(), StrongPassword));
    }

    [SqlServerFact]
    public async Task The_login_can_do_nothing_except_impersonate_the_read_only_user()
    {
        var login = NewLogin();
        try
        {
            await DemoDatabase.CreateAgentLoginAsync(db.Connection, login, StrongPassword);

            // As itself: no table access at all.
            var denied = await Assert.ThrowsAsync<SqlException>(() => AsLoginAsync<int>(db.Connection, login, "SELECT COUNT(*) FROM wms.Items;"));
            Assert.Equal(229, denied.Number);   // SELECT permission denied

            // Through the intended route: reads work...
            Assert.True(await AsLoginAsync<int>(db.Connection, login, "SELECT COUNT(*) FROM wms.Items;", thenUser: "tool_reader") > 0);

            // ...and writes still do not, even through impersonation.
            var write = await Assert.ThrowsAsync<SqlException>(() =>
                AsLoginAsync<int>(db.Connection, login, "DELETE FROM wms.Items WHERE 1 = 0; SELECT 1;", thenUser: "tool_reader"));
            Assert.Equal(229, write.Number);   // DELETE permission denied: checked even though no row would match
        }
        finally { await DemoDatabase.DropAgentLoginAsync(db.Connection, login); }
    }

    [SqlServerFact]
    public async Task Running_it_twice_is_harmless_and_the_login_gains_no_extra_permission()
    {
        var login = NewLogin();
        try
        {
            await DemoDatabase.CreateAgentLoginAsync(db.Connection, login, StrongPassword);
            await DemoDatabase.CreateAgentLoginAsync(db.Connection, login, StrongPassword + "2");   // rotates the password, no error

            await using var c = new SqlConnection(db.Connection);
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"""
                SELECT p.permission_name + ' ' + p.state_desc + ' ' + ISNULL(CAST(p.class_desc AS nvarchar(30)), '')
                FROM sys.database_permissions p
                JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id
                WHERE u.name = N'{login}' AND p.permission_name <> 'CONNECT'
                """, c);
            var grants = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) grants.Add(r.GetString(0));

            Assert.Equal(["IMPERSONATE GRANT DATABASE_PRINCIPAL"], grants);   // exactly one grant
        }
        finally { await DemoDatabase.DropAgentLoginAsync(db.Connection, login); }
    }

    [SqlServerFact]
    public async Task The_login_is_gone_after_cleanup_so_the_tests_leave_no_server_level_trace()
    {
        var login = NewLogin();
        await DemoDatabase.CreateAgentLoginAsync(db.Connection, login, StrongPassword);
        await DemoDatabase.DropAgentLoginAsync(db.Connection, login);

        await using var c = new SqlConnection(TestSql.ServerConnection);
        await c.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT COUNT(*) FROM sys.server_principals WHERE name = N'{login}'", c);
        Assert.Equal(0, (int)(await cmd.ExecuteScalarAsync())!);
    }
}
