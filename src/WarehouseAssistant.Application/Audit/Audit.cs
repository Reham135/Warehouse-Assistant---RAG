namespace WarehouseAssistant.Application.Audit;

/// <param name="Kind">"chat" or "embedding".</param>
/// <param name="Sent">The exact text handed to the provider client, i.e. AFTER redaction.</param>
/// <param name="Redactions">What the redaction layer removed from this call, by type (counts only).</param>
public sealed record ProviderCall(string Kind, IReadOnlyList<string> Sent, IReadOnlyDictionary<string, int> Redactions);

/// <summary>One tool the agent ran. Arguments and the result preview are stored REDACTED, like everything else in the audit log.</summary>
/// <param name="Ok">False if the tool threw (an infrastructure failure), as opposed to returning a validation error to the model.</param>
public sealed record ToolCallRecord(string Name, string ArgumentsJson, bool Ok, string? Error, long DurationMs, int ResultChars, string ResultPreview);

public sealed record AuditChunk(Guid ChunkId, string Document, string Section, float Score, bool SentToModel);

/// <summary>
/// One line of the audit log. The question is stored in REDACTED form: the raw text is never persisted,
/// so the audit trail cannot itself become a store of the personal data the redaction layer exists to contain.
/// </summary>
public sealed record AuditRecord(
    string RequestId,
    DateTimeOffset Timestamp,
    string Question,
    IReadOnlyDictionary<string, int> QuestionRedactions,
    IReadOnlyList<AuditChunk> Retrieved,
    IReadOnlyList<ProviderCall> ProviderCalls,
    string? Answer,
    bool? Declined,
    string? DeclineReason,
    IReadOnlyList<Guid> CitedChunks,
    long? InputTokens,
    long? OutputTokens,
    long TotalMs,
    string? Error,
    IReadOnlyList<ToolCallRecord>? ToolCalls = null);

public interface IAuditLog
{
    Task WriteAsync(AuditRecord record, CancellationToken ct);
}

/// <summary>
/// Collects what actually went to the provider during one request. The redacting clients write to it;
/// the answer service reads it when building the audit record. Flows with async execution, not with threads.
/// </summary>
public sealed class AuditTrail
{
    private readonly object _gate = new();
    private readonly List<ProviderCall> _calls = new();

    public void Record(ProviderCall call) { lock (_gate) _calls.Add(call); }
    public IReadOnlyList<ProviderCall> Calls { get { lock (_gate) return _calls.ToList(); } }

    private readonly List<ToolCallRecord> _tools = new();
    public void RecordTool(ToolCallRecord call) { lock (_gate) _tools.Add(call); }
    public IReadOnlyList<ToolCallRecord> ToolCalls { get { lock (_gate) return _tools.ToList(); } }
}

public static class AuditScope
{
    private static readonly AsyncLocal<AuditTrail?> Holder = new();

    /// <summary>Null outside a request (e.g. during bulk ingestion), in which case nothing is recorded.</summary>
    public static AuditTrail? Current => Holder.Value;

    public static IDisposable Begin(out AuditTrail trail)
    {
        var previous = Holder.Value;
        trail = new AuditTrail();
        Holder.Value = trail;
        return new Restore(previous);
    }

    private sealed class Restore(AuditTrail? previous) : IDisposable
    {
        public void Dispose() => Holder.Value = previous;
    }
}
