using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Options;

namespace WarehouseAssistant.Infrastructure.Audit;

/// <summary>
/// Append-only JSON Lines file, one record per request. Simple and greppable, which is the right size for Phase 1.
/// Not tamper-evident, not rotated, not access-controlled: see the README limitations.
/// </summary>
public sealed class FileAuditLog(IOptions<PathsOptions> paths) : IAuditLog, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // One writer at a time so concurrent requests cannot interleave partial lines.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(AuditRecord record, CancellationToken ct)
    {
        var path = Path.GetFullPath(paths.Value.AuditLogPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var line = JsonSerializer.Serialize(record, Json) + "\n";

        await _gate.WaitAsync(ct);
        try { await File.AppendAllTextAsync(path, line, ct); }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}
