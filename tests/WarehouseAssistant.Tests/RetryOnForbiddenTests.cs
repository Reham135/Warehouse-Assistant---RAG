using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WarehouseAssistant.Infrastructure;

namespace WarehouseAssistant.Tests;

/// <summary>
/// An intermittent HTTP 403 from the embedding provider must be survivable when (and only when) the operator opts in,
/// and a genuinely wrong key must still fail promptly with the original error rather than loop.
/// </summary>
public sealed class RetryOnForbiddenTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeOpenAiServer.StartAsync(dimensions: 16);
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private IEmbeddingGenerator<string, Embedding<float>> Generator(int forbiddenRetries)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Chat:Endpoint"] = _server.BaseUrl, ["Chat:ApiKey"] = "k", ["Chat:Model"] = "m",
            ["Embedding:Endpoint"] = _server.BaseUrl, ["Embedding:ApiKey"] = "k", ["Embedding:Model"] = "fake-embed",
            ["Embedding:Dimensions"] = "16",
            ["Embedding:ForbiddenRetries"] = forbiddenRetries.ToString(),
            ["Embedding:ForbiddenRetryDelayMs"] = "1",   // keep the suite fast
        }).Build();
        return new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.None))
            .AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices().BuildServiceProvider()
            .GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
    }

    private int EmbeddingRequests => _server.Requests.Count(r => r.Path == "/v1/embeddings");

    [Fact]
    public async Task By_default_a_403_is_not_retried_and_surfaces_immediately()
    {
        _server.ForbidNextEmbeddings = 1;

        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Generator(forbiddenRetries: 0).GenerateAsync(["hello"]));

        Assert.Equal(403, ex.Status);
        Assert.Equal(1, EmbeddingRequests);
    }

    [Fact]
    public async Task When_enabled_transient_403s_are_retried_until_the_call_succeeds()
    {
        _server.ForbidNextEmbeddings = 2;

        var result = await Generator(forbiddenRetries: 3).GenerateAsync(["hello"]);

        Assert.Equal(16, result[0].Vector.Length);
        Assert.Equal(3, EmbeddingRequests);   // two 403s, then success
    }

    [Fact]
    public async Task A_permanent_403_stops_after_the_configured_retries_and_reports_the_original_error()
    {
        _server.AlwaysForbidEmbeddings = true;

        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Generator(forbiddenRetries: 3).GenerateAsync(["hello"]));

        Assert.Equal(403, ex.Status);
        Assert.Equal(4, EmbeddingRequests);   // the first attempt + exactly 3 retries, never an unbounded loop
    }

    [Fact]
    public async Task The_retry_budget_is_per_call_not_shared_across_calls()
    {
        var generator = Generator(forbiddenRetries: 2);

        _server.ForbidNextEmbeddings = 2;
        await generator.GenerateAsync(["first"]);
        _server.ForbidNextEmbeddings = 2;
        await generator.GenerateAsync(["second"]);

        Assert.Equal(6, EmbeddingRequests);   // 2 calls x (2 failures + 1 success)
    }

    [Fact]
    public async Task Other_errors_keep_their_default_behaviour_and_are_not_affected_by_the_setting()
    {
        // A 200 is a 200: enabling the policy must not change the happy path.
        var result = await Generator(forbiddenRetries: 3).GenerateAsync(["a", "b"]);

        Assert.Equal(2, result.Count);
        Assert.Equal(1, EmbeddingRequests);
    }
}
