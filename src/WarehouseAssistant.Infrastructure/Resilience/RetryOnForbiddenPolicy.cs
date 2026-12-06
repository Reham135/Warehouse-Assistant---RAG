using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;

namespace WarehouseAssistant.Infrastructure.Resilience;

/// <summary>
/// Retries HTTP 403 in addition to what the SDK retries by default (408, 429, 5xx).
///
/// A 403 is normally permanent (wrong key, no access), and the SDK is right not to retry it. This exists because one
/// provider was observed returning occasional <c>PERMISSION_DENIED</c> on requests that succeed when repeated, roughly
/// 1 in 10, which would abort a long ingestion run. It is therefore OPT-IN (<c>Embedding:ForbiddenRetries</c>, default 0)
/// and BOUNDED: a genuinely wrong key costs a few extra seconds and then fails with the original error, it never loops.
/// The underlying cause of the provider's behaviour is not known.
/// </summary>
public sealed class RetryOnForbiddenPolicy(int forbiddenRetries, TimeSpan baseDelay)
    : ClientRetryPolicy(Math.Max(3, forbiddenRetries))
{
    // Attempts used per message, so the bound holds regardless of how the base class counts.
    private readonly ConditionalWeakTable<PipelineMessage, StrongBox<int>> _forbiddenSeen = new();

    protected override bool ShouldRetry(PipelineMessage message, Exception? exception) =>
        IsRetriableForbidden(message) || base.ShouldRetry(message, exception);

    protected override async ValueTask<bool> ShouldRetryAsync(PipelineMessage message, Exception? exception) =>
        IsRetriableForbidden(message) || await base.ShouldRetryAsync(message, exception).ConfigureAwait(false);

    protected override TimeSpan GetNextDelay(PipelineMessage message, int tryCount) =>
        message.Response?.Status == 403 ? baseDelay * tryCount : base.GetNextDelay(message, tryCount);

    private bool IsRetriableForbidden(PipelineMessage message)
    {
        if (message.Response?.Status != 403) return false;
        var counter = _forbiddenSeen.GetOrCreateValue(message);
        counter.Value++;
        return counter.Value <= forbiddenRetries;
    }
}
