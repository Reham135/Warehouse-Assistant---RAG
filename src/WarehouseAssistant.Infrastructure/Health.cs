using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Options;

namespace WarehouseAssistant.Infrastructure.Health;

/// <summary>Readiness: Qdrant REST port answers /readyz. (REST 6333 is used for health only; data access is gRPC.)</summary>
public sealed class QdrantHealthCheck(IHttpClientFactory http, IOptions<QdrantOptions> opts) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var o = opts.Value;
            var scheme = o.UseTls ? "https" : "http";
            using var resp = await http.CreateClient("health").GetAsync($"{scheme}://{o.Host}:6333/readyz", ct);
            return resp.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy($"Qdrant returned {(int)resp.StatusCode}");
        }
        catch (Exception ex) { return HealthCheckResult.Unhealthy("Qdrant unreachable", ex); }
    }
}

/// <summary>Readiness: each distinct model endpoint answers GET {Endpoint}/models (Ollama and hosted OpenAI-compatible APIs both do).</summary>
public sealed class ModelEndpointHealthCheck(IHttpClientFactory http, IOptions<ChatModelOptions> chat, IOptions<EmbeddingOptions> embedding) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var targets = new[] { ("chat", chat.Value.Endpoint, chat.Value.ApiKey), ("embedding", embedding.Value.Endpoint, embedding.Value.ApiKey) }
            .DistinctBy(t => t.Item2);
        var failures = new List<string>();
        foreach (var (name, endpoint, key) in targets)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, endpoint.TrimEnd('/') + "/models");
                req.Headers.Authorization = new("Bearer", key);
                using var resp = await http.CreateClient("health").SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) failures.Add($"{name}: HTTP {(int)resp.StatusCode}");
            }
            catch (Exception) { failures.Add($"{name}: unreachable"); }
        }
        return failures.Count == 0 ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(string.Join("; ", failures));
    }
}
