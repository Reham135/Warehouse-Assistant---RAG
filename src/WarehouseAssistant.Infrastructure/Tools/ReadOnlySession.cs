using Microsoft.Data.SqlClient;

namespace WarehouseAssistant.Infrastructure.Tools;

/// <summary>
/// A connection whose session impersonates <c>tool_reader</c>, a database user with no login that can only read (see
/// DemoSchema). Even a bug in a tool's SQL cannot change data: the database refuses.
///
/// Disposing REVERTs the impersonation BEFORE the connection returns to the pool. This is not optional. Impersonation by a
/// database user (EXECUTE AS USER) confines the session to that database, and the pool's own reset then fails on reuse with
/// "the session is in the kill state". Found by the tests the first time two tool calls reused a pooled connection.
///
/// Honest limit: the connection itself may belong to a sysadmin (here, your Windows account), and a sysadmin could issue
/// REVERT. Our tools only run fixed, parameterised SELECTs and never accept SQL from the model, so that cannot happen through
/// them, but this is defence in depth, not a security boundary. In production, connect as a least-privilege login instead.
/// </summary>
public sealed class ReadOnlySession : IAsyncDisposable
{
    public const string ReaderUser = "tool_reader";

    public SqlConnection Connection { get; }

    private ReadOnlySession(SqlConnection connection) => Connection = connection;

    public static async Task<ReadOnlySession> OpenAsync(string connectionString, CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var impersonate = new SqlCommand($"EXECUTE AS USER = '{ReaderUser}'", connection);   // constant, not user input
            await impersonate.ExecuteNonQueryAsync(ct);
            return new ReadOnlySession(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var reverted = false;
        try
        {
            if (Connection.State == System.Data.ConnectionState.Open)
            {
                await using var revert = new SqlCommand("REVERT", Connection);
                await revert.ExecuteNonQueryAsync();
                reverted = true;
            }
        }
        catch (Exception)
        {
            // The connection is unusable. Do not let it go back to the pool in an impersonated state.
        }
        finally
        {
            await Connection.DisposeAsync();
            if (!reverted) SqlConnection.ClearPool(Connection);
        }
    }
}
