using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace WarehouseAssistant.Infrastructure.Resilience;

/// <summary>
/// Retries a chat call that failed because the provider is rate-limiting or briefly overloaded (HTTP 429 or 503).
///
/// Free tiers meter per minute, and an agent makes several model calls per question, so a 429 is the normal state of affairs and
/// not an edge case (a probe saw 5 of 11 questions fail that way one second apart). The rules:
///  - wait for what the PROVIDER asks (a Retry-After header, or "retry in 25s" / retryDelay in its error body); with no hint,
///    back off exponentially from <c>baseDelay</c>;
///  - never wait longer than <c>maxDelay</c>: if the provider asks for more, fail immediately with the original error instead of
///    hanging a user's request for minutes;
///  - retry at most <c>maxRetries</c> times, then surface the original error;
///  - only 429 and 503. A 400, 401 or 404 is our bug or a bad key and retrying it would only hide that.
/// Streaming is not retried (a retry after partial output would duplicate it).
/// </summary>
public sealed partial class RateLimitRetryChatClient : DelegatingChatClient
{
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly ILogger? _logger;

    public RateLimitRetryChatClient(IChatClient inner, int maxRetries, TimeSpan baseDelay, TimeSpan maxDelay, ILogger? logger = null) : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        _maxRetries = maxRetries;
        _baseDelay = baseDelay;
        _maxDelay = maxDelay;
        _logger = logger;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var materialised = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();   // enumerated more than once on retry
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await base.GetResponseAsync(materialised, options, cancellationToken);
            }
            catch (Exception ex) when (attempt < _maxRetries && IsRetryable(ex, out var hint))
            {
                var delay = hint ?? Backoff(attempt);
                if (delay > _maxDelay)
                {
                    _logger?.LogWarning("Provider asked to wait {Delay} which exceeds the {Max} limit; not retrying.", delay, _maxDelay);
                    throw;
                }
                _logger?.LogWarning("Provider rate-limited or busy (attempt {Attempt} of {Total}); waiting {Delay}.", attempt + 1, _maxRetries + 1, delay);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private TimeSpan Backoff(int attempt)
    {
        var seconds = _baseDelay.TotalSeconds * Math.Pow(2, attempt);
        var jittered = seconds * (1 + Random.Shared.NextDouble() * 0.2);   // spread simultaneous retries apart
        return TimeSpan.FromSeconds(Math.Min(jittered, _maxDelay.TotalSeconds));
    }

    /// <summary>429 (rate limit) and 500, 502, 503, 504 (server-side trouble, usually temporary) are retryable. <paramref name="hint"/> is what the provider asked us to wait, if it said.</summary>
    public static bool IsRetryable(Exception ex, out TimeSpan? hint)
    {
        hint = null;
        switch (ex)
        {
            case ClientResultException c when c.Status is 429 or 500 or 502 or 503 or 504:
                hint = HintFrom(c);
                return true;
            case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout }:
                return true;
            case AggregateException a:
                foreach (var inner in a.InnerExceptions)
                    if (IsRetryable(inner, out hint)) return true;
                return false;
            default:
                return ex.InnerException is not null && IsRetryable(ex.InnerException, out hint);
        }
    }

    private static TimeSpan? HintFrom(ClientResultException c)
    {
        try
        {
            var response = c.GetRawResponse();
            if (response is null) return null;
            if (response.Headers.TryGetValue("Retry-After", out var header) &&
                double.TryParse(header, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return TimeSpan.FromSeconds(seconds);

            return ParseRetryDelay(response.Content?.ToString());
        }
        catch (Exception)
        {
            return null;   // a hint we cannot read is not a reason to fail
        }
    }

    /// <summary>
    /// Reads a retry hint from a provider error body: Google sends <c>"retryDelay": "25s"</c> and a message "Please retry in 25.3s".
    /// Returns null when there is none.
    /// </summary>
    public static TimeSpan? ParseRetryDelay(string? body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        var m = RetryDelay().Match(body);
        return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
            ? TimeSpan.FromSeconds(s)
            : null;
    }

    [GeneratedRegex(@"(?:""retryDelay""\s*:\s*""|retry in\s+)(\d+(?:\.\d+)?)s", RegexOptions.IgnoreCase)]
    private static partial Regex RetryDelay();
}
