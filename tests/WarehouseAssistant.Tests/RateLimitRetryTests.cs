using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.AI;
using OpenAI;
using WarehouseAssistant.Infrastructure.Resilience;

namespace WarehouseAssistant.Tests;

public class RetryDelayParsingTests
{
    [Theory]
    [InlineData("{\"error\":{\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.RetryInfo\",\"retryDelay\":\"25s\"}]}}", 25.0)]
    [InlineData("{\"retryDelay\": \"0.5s\"}", 0.5)]
    [InlineData("You exceeded your quota. Please retry in 25.316370858s.", 25.316370858)]
    [InlineData("Please Retry In 3s", 3.0)]
    public void Provider_retry_hints_are_read(string body, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), RateLimitRetryChatClient.ParseRetryDelay(body));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"error\":\"nothing useful here\"}")]
    [InlineData("retry in soon")]
    public void No_hint_means_null(string? body) => Assert.Null(RateLimitRetryChatClient.ParseRetryDelay(body));

    [Fact]
    public void Only_rate_limits_and_server_side_errors_are_retryable()
    {
        Assert.True(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests), out _));
        Assert.True(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable), out _));
        Assert.True(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.InternalServerError), out _));
        Assert.True(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.BadGateway), out _));
        Assert.True(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.GatewayTimeout), out _));
        Assert.False(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.BadRequest), out _));
        Assert.False(RateLimitRetryChatClient.IsRetryable(new HttpRequestException("x", null, HttpStatusCode.Unauthorized), out _));
        Assert.False(RateLimitRetryChatClient.IsRetryable(new InvalidOperationException("our bug"), out _));
    }

    [Fact]
    public void A_retryable_error_wrapped_in_another_exception_is_still_found()
    {
        var wrapped = new AggregateException(new InvalidOperationException("noise"), new HttpRequestException("x", null, HttpStatusCode.TooManyRequests));
        Assert.True(RateLimitRetryChatClient.IsRetryable(wrapped, out _));
        Assert.True(RateLimitRetryChatClient.IsRetryable(new Exception("outer", new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable)), out _));
    }
}

public sealed class RateLimitRetryTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeOpenAiServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    /// <summary>The SDK's own retry is switched off so these tests exercise OUR policy, and nothing else.</summary>
    private IChatClient Client(int maxRetries = 3, double baseDelayMs = 10, double maxDelaySeconds = 2)
    {
        var inner = new OpenAIClient(new ApiKeyCredential("k"),
            new OpenAIClientOptions { Endpoint = new Uri(_server.BaseUrl), RetryPolicy = new ClientRetryPolicy(0) })
            .GetChatClient("fake-chat").AsIChatClient();
        return new RateLimitRetryChatClient(inner, maxRetries, TimeSpan.FromMilliseconds(baseDelayMs), TimeSpan.FromSeconds(maxDelaySeconds));
    }

    private static Task<ChatResponse> Ask(IChatClient c, CancellationToken ct = default) => c.GetResponseAsync("hello", cancellationToken: ct);

    [Fact]
    public async Task Transient_429s_are_retried_until_the_call_succeeds()
    {
        _server.ThenFail(2, 429).ThenSay("finally");

        var response = await Ask(Client());

        Assert.Equal("finally", response.Text);
        Assert.Equal(3, _server.ChatRequests);
    }

    [Fact]
    public async Task A_503_overload_is_retried_too()
    {
        _server.ThenFail(1, 503).ThenSay("recovered");
        Assert.Equal("recovered", (await Ask(Client())).Text);
        Assert.Equal(2, _server.ChatRequests);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public async Task Temporary_server_errors_are_retried_too(int status)
    {
        _server.ThenFail(2, status).ThenSay("recovered");

        Assert.Equal("recovered", (await Ask(Client())).Text);
        Assert.Equal(3, _server.ChatRequests);
    }

    [Fact]
    public async Task A_server_error_that_never_clears_stops_after_the_configured_retries()
    {
        _server.ThenFail(50, 500);

        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Ask(Client(maxRetries: 2)));

        Assert.Equal(500, ex.Status);
        Assert.Equal(3, _server.ChatRequests);
    }

    [Fact]
    public async Task A_permanent_429_stops_after_the_configured_retries_and_surfaces_the_original_error()
    {
        _server.ThenFail(50, 429);

        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Ask(Client(maxRetries: 3)));

        Assert.Equal(429, ex.Status);
        Assert.Equal(4, _server.ChatRequests);   // the first attempt plus exactly 3 retries, never an unbounded loop
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    public async Task Errors_that_are_our_fault_or_permanent_are_never_retried(int status)
    {
        _server.ThenFail(5, status);

        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Ask(Client()));

        Assert.Equal(status, ex.Status);
        Assert.Equal(1, _server.ChatRequests);
    }

    [Fact]
    public async Task Zero_retries_means_the_first_failure_is_final()
    {
        _server.ThenFail(1, 429).ThenSay("never reached");
        await Assert.ThrowsAsync<ClientResultException>(() => Ask(Client(maxRetries: 0)));
        Assert.Equal(1, _server.ChatRequests);
    }

    [Fact]
    public async Task A_Retry_After_header_is_honoured()
    {
        _server.ThenFail(1, 429, retryAfterSeconds: 1).ThenSay("after the wait");

        var sw = Stopwatch.StartNew();
        var response = await Ask(Client(baseDelayMs: 1));

        Assert.Equal("after the wait", response.Text);
        Assert.InRange(sw.ElapsedMilliseconds, 900, 4000);   // waited for what the provider asked, not the 1 ms base delay
        Assert.Equal(2, _server.ChatRequests);
    }

    [Fact]
    public async Task A_retry_hint_in_the_error_body_is_honoured()
    {
        _server.ThenFail(1, 429, body: "{\"error\":{\"message\":\"Quota exceeded. Please retry in 0.6s.\"}}").ThenSay("ok");

        var sw = Stopwatch.StartNew();
        await Ask(Client(baseDelayMs: 1));

        Assert.InRange(sw.ElapsedMilliseconds, 500, 3000);
    }

    [Fact]
    public async Task When_the_provider_asks_for_longer_than_we_will_wait_the_call_fails_fast_instead_of_hanging()
    {
        _server.ThenFail(1, 429, retryAfterSeconds: 60).ThenSay("would have worked after a minute");

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<ClientResultException>(() => Ask(Client(maxDelaySeconds: 2)));

        Assert.Equal(429, ex.Status);
        Assert.Equal(1, _server.ChatRequests);               // no retry at all
        Assert.True(sw.ElapsedMilliseconds < 1500, $"waited {sw.ElapsedMilliseconds} ms instead of failing immediately");
    }

    [Fact]
    public async Task Cancelling_during_the_wait_stops_promptly()
    {
        _server.ThenFail(1, 429, retryAfterSeconds: 5).ThenSay("unreached");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ask(Client(maxDelaySeconds: 10), cts.Token));

        Assert.True(sw.ElapsedMilliseconds < 3000);
        Assert.Equal(1, _server.ChatRequests);
    }

    [Fact]
    public async Task Without_a_hint_the_wait_grows_exponentially_but_is_capped()
    {
        _server.ThenFail(3, 429).ThenSay("ok");

        var sw = Stopwatch.StartNew();
        await Ask(Client(maxRetries: 3, baseDelayMs: 100, maxDelaySeconds: 1));

        // waits of about 100 + 200 + 400 ms (plus up to 20% jitter)
        Assert.InRange(sw.ElapsedMilliseconds, 650, 2500);
    }
}
