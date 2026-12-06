using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace WarehouseAssistant.Infrastructure.Data;

public enum CreateOutcome { Created, AlreadyPresent }

/// <param name="Exists">The database exists on the server.</param>
/// <param name="HasMarker">It carries this project's marker, i.e. this project created it.</param>
/// <param name="Complete">The seed finished.</param>
/// <param name="IsCurrent">The data in the database is byte-for-byte what the current generator produces (compared by fingerprint).</param>
public sealed record DemoDatabaseStatus(string Name, bool Exists, bool HasMarker, bool Complete, int? SeedVersion, IReadOnlyDictionary<string, int> RowCounts, bool IsCurrent = false);

/// <summary>
/// Creates, seeds, inspects and resets the demo warehouse database on a SQL Server instance.
///
/// SAFETY, because this runs against a developer's real SQL Server that holds other databases:
///  - the target name must match ^KestrelBayWms[A-Za-z0-9_]*$ or nothing happens, so it can never be pointed at another database;
///  - a database is only ever dropped if it carries this project's marker table;
///  - a database that exists WITHOUT the marker and already contains tables is never modified;
///  - the database name is validated before being placed in DDL, because identifiers cannot be passed as parameters.
/// </summary>
public static partial class DemoDatabase
{
    public const string MarkerName = "KestrelBayWms-demo";

    [GeneratedRegex("^KestrelBayWms[A-Za-z0-9_]*$")]
    private static partial Regex AllowedName();

    public static string DatabaseNameOf(string connectionString)
    {
        var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (!AllowedName().IsMatch(name ?? ""))
            throw new InvalidOperationException(
                $"Refusing to touch database '{name}': this tool only manages databases named KestrelBayWms (optionally followed by letters, digits or underscores).");
        return name!;
    }

    private static string MasterOf(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;

    public static async Task<bool> CanConnectAsync(string connectionString, CancellationToken ct = default)
    {
        try
        {
            await using var c = new SqlConnection(MasterOf(connectionString));
            await c.OpenAsync(ct);
            return true;
        }
        catch (Exception) { return false; }
    }

    public static async Task<DemoDatabaseStatus> GetStatusAsync(string connectionString, CancellationToken ct = default)
    {
        var name = DatabaseNameOf(connectionString);
        if (!await ExistsAsync(connectionString, name, ct))
            return new DemoDatabaseStatus(name, false, false, false, null, new Dictionary<string, int>());

        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);

        var hasMarkerTable = (int)(await Scalar(c, "SELECT CASE WHEN OBJECT_ID('dbo.DemoMarker') IS NULL THEN 0 ELSE 1 END", ct))! == 1;
        if (!hasMarkerTable) return new DemoDatabaseStatus(name, true, false, false, null, new Dictionary<string, int>());

        // A marker written by older code has no SeedHash column: that is simply "stale", never an error, so --reset can repair it.
        var hasHashColumn = (await Scalar(c, "SELECT COL_LENGTH('dbo.DemoMarker', 'SeedHash')", ct)) is not null and not DBNull;
        var markerSql = hasHashColumn
            ? "SELECT SeedVersion, Complete, SeedHash FROM dbo.DemoMarker WHERE Name = @n"
            : "SELECT SeedVersion, Complete, CAST(NULL AS nvarchar(64)) FROM dbo.DemoMarker WHERE Name = @n";
        await using var cmd = new SqlCommand(markerSql, c);
        cmd.Parameters.AddWithValue("@n", MarkerName);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new DemoDatabaseStatus(name, true, false, false, null, new Dictionary<string, int>());
        var version = reader.GetInt32(0);
        var complete = reader.GetBoolean(1);
        var storedHash = reader.IsDBNull(2) ? null : reader.GetString(2);
        await reader.CloseAsync();

        var counts = new Dictionary<string, int>();
        foreach (var table in DemoSchema.TableLoadOrder)
            counts[table] = (int)(await Scalar(c, $"SELECT COUNT(*) FROM {table}", ct))!;   // table names come from our own constant list
        var current = complete && storedHash == DemoData.ComputeHash(DemoData.Generate());
        return new DemoDatabaseStatus(name, true, true, complete, version, counts, current);
    }

    /// <summary>Creates and seeds the database if it does not exist. Does nothing if it already exists and is complete.</summary>
    public static async Task<CreateOutcome> CreateAsync(string connectionString, CancellationToken ct = default)
    {
        var name = DatabaseNameOf(connectionString);
        var status = await GetStatusAsync(connectionString, ct);

        if (status.Exists && status.HasMarker && status.Complete)
        {
            if (!status.IsCurrent)
                throw new InvalidOperationException($"Database '{name}' was seeded with different data than the current code generates (the code changed since it was built). Run with --reset to rebuild it.");
            return CreateOutcome.AlreadyPresent;
        }
        if (status.Exists && status.HasMarker)
            throw new InvalidOperationException($"Database '{name}' exists but its seed did not finish. Run with --reset to rebuild it.");
        if (status.Exists && await HasUserTablesAsync(connectionString, ct))
            throw new InvalidOperationException($"Database '{name}' already exists, was not created by this project, and contains tables. It was left untouched.");

        if (!status.Exists) await ExecuteOnMasterAsync(connectionString, $"CREATE DATABASE [{name}]", ct);
        await BuildAsync(connectionString, ct);
        return CreateOutcome.Created;
    }

    /// <summary>Drops (only if it carries the marker) and rebuilds the database.</summary>
    public static async Task ResetAsync(string connectionString, CancellationToken ct = default)
    {
        await DropAsync(connectionString, ct);
        await CreateAsync(connectionString, ct);
    }

    public static async Task DropAsync(string connectionString, CancellationToken ct = default)
    {
        var name = DatabaseNameOf(connectionString);
        var status = await GetStatusAsync(connectionString, ct);
        if (!status.Exists) return;
        if (!status.HasMarker)
            throw new InvalidOperationException($"Refusing to drop '{name}': it does not carry this project's marker, so it may not be ours.");

        await ExecuteOnMasterAsync(connectionString,
            $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]", ct);
    }

    // ---- internals -------------------------------------------------------------------------------------------------

    private static async Task BuildAsync(string connectionString, CancellationToken ct)
    {
        var data = DemoData.Generate();
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);

        foreach (var sql in DemoSchema.Statements)
        {
            await using var cmd = new SqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Marker first, marked incomplete: if anything below fails, the database is still recognisably ours and can be reset.
        await using (var m = new SqlCommand("INSERT dbo.DemoMarker(Name, SeedVersion, SeedHash, Complete, CreatedUtc) VALUES (@n, @v, @h, 0, SYSUTCDATETIME())", c))
        {
            m.Parameters.AddWithValue("@n", MarkerName);
            m.Parameters.AddWithValue("@v", DemoData.SeedVersion);
            m.Parameters.AddWithValue("@h", DemoData.ComputeHash(data));
            await m.ExecuteNonQueryAsync(ct);
        }

        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await Load(c, tx, "wms.Items", data.Items, ct);
        await Load(c, tx, "wms.Locations", data.Locations, ct);
        await Load(c, tx, "wms.StockLevels", data.StockLevels, ct);
        await Load(c, tx, "wms.Suppliers", data.Suppliers, ct);
        await Load(c, tx, "wms.InboundShipments", data.InboundShipments, ct);
        await Load(c, tx, "wms.InboundLines", data.InboundLines, ct);
        await Load(c, tx, "wms.Customers", data.Customers, ct);
        await Load(c, tx, "wms.Orders", data.Orders, ct);
        await Load(c, tx, "wms.OrderLines", data.OrderLines, ct);
        await Load(c, tx, "wms.Returns", data.Returns, ct);

        await using (var done = new SqlCommand("UPDATE dbo.DemoMarker SET Complete = 1 WHERE Name = @n", c, tx))
        {
            done.Parameters.AddWithValue("@n", MarkerName);
            await done.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task Load<T>(SqlConnection c, SqlTransaction tx, string table, IEnumerable<T> rows, CancellationToken ct)
    {
        var dataTable = ToTable(rows);
        // CheckConstraints: bulk copy skips CHECK and FOREIGN KEY validation unless asked, which would defeat the schema's rules.
        using var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = table, BatchSize = 1000 };
        foreach (DataColumn col in dataTable.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
        await bulk.WriteToServerAsync(dataTable, ct);
    }

    private static DataTable ToTable<T>(IEnumerable<T> rows)
    {
        var props = typeof(T).GetProperties();
        var table = new DataTable();
        foreach (var p in props) table.Columns.Add(p.Name, Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType);
        foreach (var r in rows) table.Rows.Add(props.Select(p => p.GetValue(r) ?? DBNull.Value).ToArray());
        return table;
    }

    [GeneratedRegex("^wms_[a-z0-9_]{1,40}$")]
    private static partial Regex AllowedLogin();

    /// <summary>
    /// Creates (or updates the password of) a SQL login for the API to connect as, with the least privilege that still works:
    /// it may connect and may IMPERSONATE the read-only <c>tool_reader</c> user, and nothing else. It cannot read a table
    /// itself, so even if impersonation were skipped by a bug the connection would be refused instead of reading as an admin.
    /// Only for a database that is ours (has the marker). The login name is validated before being placed in DDL.
    /// </summary>
    public static async Task CreateAgentLoginAsync(string connectionString, string login, string password, CancellationToken ct = default)
    {
        var db = DatabaseNameOf(connectionString);
        if (!AllowedLogin().IsMatch(login ?? ""))
            throw new InvalidOperationException("The agent login name must start with 'wms_' and then use only lower-case letters, digits or underscores (at most 44 characters).");
        if (string.IsNullOrEmpty(password) || password.Length < 12)
            throw new InvalidOperationException("The agent login password must be at least 12 characters.");

        var status = await GetStatusAsync(connectionString, ct);
        if (!status.Exists || !status.HasMarker || !status.Complete)
            throw new InvalidOperationException($"'{db}' is not a complete demo database created by this tool; create it first (--create).");

        var pw = password.Replace("'", "''");
        await ExecuteOnMasterAsync(connectionString, $"""
            IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{login}')
                ALTER LOGIN [{login}] WITH PASSWORD = N'{pw}';
            ELSE
                CREATE LOGIN [{login}] WITH PASSWORD = N'{pw}', CHECK_POLICY = ON, DEFAULT_DATABASE = [{db}];
            """, ct);

        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'{login}')
                CREATE USER [{login}] FOR LOGIN [{login}];
            GRANT IMPERSONATE ON USER::tool_reader TO [{login}];
            """, c);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Removes a login made by <see cref="CreateAgentLoginAsync"/> (used by tests; harmless if it does not exist).</summary>
    public static async Task DropAgentLoginAsync(string connectionString, string login, CancellationToken ct = default)
    {
        if (!AllowedLogin().IsMatch(login ?? "")) throw new InvalidOperationException("Not an agent login name.");
        DatabaseNameOf(connectionString);
        await ExecuteOnMasterAsync(connectionString, $"IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{login}') DROP LOGIN [{login}];", ct);
    }

    private static async Task<bool> ExistsAsync(string connectionString, string name, CancellationToken ct)
    {
        await using var c = new SqlConnection(MasterOf(connectionString));
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @n", c);
        cmd.Parameters.AddWithValue("@n", name);
        return (int)(await cmd.ExecuteScalarAsync(ct))! > 0;
    }

    private static async Task<bool> HasUserTablesAsync(string connectionString, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return (int)(await Scalar(c, "SELECT COUNT(*) FROM sys.tables", ct))! > 0;
    }

    private static async Task ExecuteOnMasterAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var c = new SqlConnection(MasterOf(connectionString));
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c);
        return await cmd.ExecuteScalarAsync(ct);
    }
}
