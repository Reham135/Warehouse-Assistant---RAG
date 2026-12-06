using WarehouseAssistant.Infrastructure.Data;

// Creates and seeds the demo warehouse database used by Phase 2. Safe by construction: it only ever touches a database
// named KestrelBayWms*, and only drops one that carries this project's marker. See DemoDatabase for the rules.

const string Usage = """
    Demo warehouse database setup

    Usage: dotnet run --project src/WarehouseAssistant.DbSetup -- <command> [--connection "<connection string>"]

      --status    show whether the database exists, whether it is ours and complete, and row counts (changes nothing)
      --create    create and seed it if it does not exist; does nothing if it is already complete
      --reset     drop it (only if it carries our marker) and rebuild it from scratch
      --agent-login NAME   after create/reset, also create a least-privilege SQL login NAME (must start wms_) that can only
                  connect and impersonate the read-only tool user; the password is read from the WMS_AGENT_PASSWORD
                  environment variable (at least 12 characters), never from the command line

    The connection string defaults to the local SQL Server Express instance with Windows authentication:
      Server=.\SQLEXPRESS;Database=KestrelBayWms;Integrated Security=True;TrustServerCertificate=True
    Override it with --connection or the ConnectionStrings__Warehouse environment variable.
    The database name must start with KestrelBayWms; any other name is refused.
    """;

var loginIndex = Array.IndexOf(args, "--agent-login");
var agentLogin = loginIndex >= 0 && loginIndex + 1 < args.Length ? args[loginIndex + 1] : null;
var command = args.FirstOrDefault(a => a is "--status" or "--create" or "--reset");
if (command is null || args.Contains("--help"))
{
    Console.WriteLine(Usage);
    return command is null && !args.Contains("--help") ? 2 : 0;
}

var connectionIndex = Array.IndexOf(args, "--connection");
var connection =
    connectionIndex >= 0 && connectionIndex + 1 < args.Length ? args[connectionIndex + 1]
    : Environment.GetEnvironmentVariable("ConnectionStrings__Warehouse")
      ?? @"Server=.\SQLEXPRESS;Database=KestrelBayWms;Integrated Security=True;TrustServerCertificate=True";

try
{
    var name = DemoDatabase.DatabaseNameOf(connection);   // refuses any other name before connecting to anything
    if (!await DemoDatabase.CanConnectAsync(connection))
    {
        Console.Error.WriteLine("Cannot connect to the SQL Server instance. Is the service running (for Express: MSSQL$SQLEXPRESS)?");
        return 1;
    }

    switch (command)
    {
        case "--create":
            var outcome = await DemoDatabase.CreateAsync(connection);
            Console.WriteLine(outcome == CreateOutcome.Created ? $"Created and seeded '{name}'." : $"'{name}' already exists and is complete; nothing changed.");
            break;
        case "--reset":
            await DemoDatabase.ResetAsync(connection);
            Console.WriteLine($"Rebuilt '{name}' from scratch.");
            break;
    }

    if (agentLogin is not null)
    {
        var password = Environment.GetEnvironmentVariable("WMS_AGENT_PASSWORD") ?? "";
        await DemoDatabase.CreateAgentLoginAsync(connection, agentLogin, password);
        Console.WriteLine($"Login '{agentLogin}' can connect and impersonate the read-only tool user; it cannot read tables itself.");
    }

    var status = await DemoDatabase.GetStatusAsync(connection);
    Console.WriteLine();
    Console.WriteLine($"database : {status.Name}");
    Console.WriteLine($"exists   : {status.Exists}");
    Console.WriteLine($"ours     : {status.HasMarker}   complete: {status.Complete}   seed version: {status.SeedVersion?.ToString() ?? "-"}");
    if (status.HasMarker && status.Complete)
        Console.WriteLine(status.IsCurrent ? "data     : matches the current generator" : "data     : STALE - differs from what the current code generates; run --reset");
    foreach (var (table, count) in status.RowCounts) Console.WriteLine($"  {table,-24}{count,6} rows");
    return 0;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 3;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}
