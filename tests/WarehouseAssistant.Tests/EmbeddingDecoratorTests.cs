using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Resilience;

namespace WarehouseAssistant.Tests;

public class ThrottlingEmbeddingGeneratorTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(400);

    [Fact]
    public async Task Calls_within_the_budget_are_not_delayed()
    {
        var inner = new FakeEmbedder();
        var sut = new ThrottlingEmbeddingGenerator(inner, maxInputsPerWindow: 10, Window);

        var sw = Stopwatch.StartNew();
        await sut.GenerateAsync(["a", "b", "c"]);
        await sut.GenerateAsync(["d", "e"]);

        Assert.True(sw.ElapsedMilliseconds < 300, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal([3, 2], inner.BatchSizes);
    }

    [Fact]
    public async Task A_call_that_would_exceed_the_budget_waits_for_the_window_to_roll()
    {
        var inner = new FakeEmbedder();
        var sut = new ThrottlingEmbeddingGenerator(inner, maxInputsPerWindow: 4, Window);

        await sut.GenerateAsync(["a", "b", "c", "d"]);          // spends the whole budget
        var sw = Stopwatch.StartNew();
        await sut.GenerateAsync(["e", "f"]);                     // must wait for the first call to age out

        Assert.InRange(sw.ElapsedMilliseconds, 300, 1500);
        Assert.Equal([4, 2], inner.BatchSizes);
    }

    [Fact]
    public async Task A_batch_larger_than_the_whole_budget_is_split_and_order_is_preserved()
    {
        var inner = new FakeEmbedder(dimensions: 1);
        var sut = new ThrottlingEmbeddingGenerator(inner, maxInputsPerWindow: 3, TimeSpan.FromMilliseconds(250));
        var inputs = new[] { "a", "bb", "ccc", "dddd", "eeeee", "ffffff", "ggggggg" };   // FakeEmbedder returns the text length

        var result = await sut.GenerateAsync(inputs);

        Assert.Equal([3, 3, 1], inner.BatchSizes);
        Assert.Equal([1f, 2f, 3f, 4f, 5f, 6f, 7f], result.Select(e => e.Vector.Span[0]));
    }

    [Fact]
    public async Task Concurrent_callers_share_one_budget()
    {
        var inner = new FakeEmbedder();
        var sut = new ThrottlingEmbeddingGenerator(inner, maxInputsPerWindow: 4, Window);

        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => sut.GenerateAsync([$"x{i}", $"y{i}"])));   // 6 inputs against a budget of 4

        Assert.True(sw.ElapsedMilliseconds >= 300, $"took only {sw.ElapsedMilliseconds} ms: the budget was not shared");
        Assert.Equal(6, inner.Inputs.Count);
    }

    [Fact]
    public async Task Generators_with_the_same_scope_draw_on_one_budget_and_different_scopes_do_not()
    {
        var scope = "shared-" + Guid.NewGuid();
        var a = new ThrottlingEmbeddingGenerator(new FakeEmbedder(), 4, Window, scope);
        var b = new ThrottlingEmbeddingGenerator(new FakeEmbedder(), 4, Window, scope);        // e.g. a second service provider in a sweep
        var other = new ThrottlingEmbeddingGenerator(new FakeEmbedder(), 4, Window, "other-" + Guid.NewGuid());

        await a.GenerateAsync(["1", "2", "3", "4"]);                        // spends the shared budget

        var sw = Stopwatch.StartNew();
        await other.GenerateAsync(["1", "2", "3", "4"]);                    // a different scope is unaffected
        Assert.True(sw.ElapsedMilliseconds < 250, $"other scope waited {sw.ElapsedMilliseconds} ms");

        sw.Restart();
        await b.GenerateAsync(["5", "6"]);                                  // same scope as `a`: must wait for the window
        Assert.InRange(sw.ElapsedMilliseconds, 300, 1500);
    }

    [Fact]
    public async Task An_empty_call_sends_nothing()
    {
        var inner = new FakeEmbedder();
        var result = await new ThrottlingEmbeddingGenerator(inner, 5, Window).GenerateAsync([]);
        Assert.Empty(result);
        Assert.Empty(inner.BatchSizes);
    }

    [Fact]
    public void A_budget_below_one_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThrottlingEmbeddingGenerator(new FakeEmbedder(), 0));
}

public sealed class CachingEmbeddingGeneratorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("embcache").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private CachingEmbeddingGenerator Cache(IEmbeddingGenerator<string, Embedding<float>> inner, string scope = "model|host") => new(inner, _dir, scope);

    [Fact]
    public async Task The_second_identical_call_is_served_entirely_from_disk()
    {
        var inner = new KeywordEmbedder();
        var sut = Cache(inner);

        var first = await sut.GenerateAsync(["damaged goods", "returns window"]);
        inner.Inputs.Clear();
        var second = await sut.GenerateAsync(["damaged goods", "returns window"]);

        Assert.Empty(inner.Inputs);                                   // no provider call
        Assert.Equal(first.Select(e => e.Vector.ToArray()), second.Select(e => e.Vector.ToArray()));
        Assert.Equal(2, sut.Hits);
        Assert.Equal(2, sut.Misses);
    }

    [Fact]
    public async Task Only_the_misses_are_sent_and_results_keep_the_callers_order()
    {
        var inner = new FakeEmbedder(dimensions: 1);                  // vector = text length
        var sut = Cache(inner);
        await sut.GenerateAsync(["a", "bbb"]);
        inner.Inputs.Clear(); inner.BatchSizes.Clear();

        var result = await sut.GenerateAsync(["a", "cc", "bbb", "dddd"]);

        Assert.Equal(["cc", "dddd"], inner.Inputs);                   // one batch containing just the misses
        Assert.Equal([2], inner.BatchSizes);
        Assert.Equal([1f, 2f, 3f, 4f], result.Select(e => e.Vector.Span[0]));
    }

    [Fact]
    public async Task The_cache_survives_a_new_instance_pointed_at_the_same_directory()
    {
        await Cache(new KeywordEmbedder()).GenerateAsync(["persist me"]);

        var fresh = new KeywordEmbedder();
        await Cache(fresh).GenerateAsync(["persist me"]);

        Assert.Empty(fresh.Inputs);
    }

    [Fact]
    public async Task A_different_scope_does_not_share_entries()
    {
        await Cache(new KeywordEmbedder(), scope: "model-a|host").GenerateAsync(["same text"]);

        var other = new KeywordEmbedder();
        await Cache(other, scope: "model-b|host").GenerateAsync(["same text"]);

        Assert.Equal(["same text"], other.Inputs);
    }

    [Fact]
    public async Task A_corrupt_cache_file_is_treated_as_a_miss_and_repaired()
    {
        var sut = Cache(new KeywordEmbedder());
        await sut.GenerateAsync(["fragile"]);
        foreach (var f in Directory.GetFiles(_dir, "*.f32")) File.WriteAllBytes(f, [1, 2, 3]);   // not a multiple of 4 bytes

        var inner = new KeywordEmbedder();
        var result = await Cache(inner).GenerateAsync(["fragile"]);

        Assert.Equal(["fragile"], inner.Inputs);
        Assert.Equal(KeywordEmbedder.Dimensions, result[0].Vector.Length);
        var inner2 = new KeywordEmbedder();
        await Cache(inner2).GenerateAsync(["fragile"]);
        Assert.Empty(inner2.Inputs);                                  // repaired: now a hit
    }

    [Fact]
    public async Task Duplicates_in_one_call_and_empty_calls_are_handled()
    {
        var sut = Cache(new KeywordEmbedder());
        Assert.Empty(await sut.GenerateAsync([]));

        var result = await sut.GenerateAsync(["x y", "x y"]);

        Assert.Equal(2, result.Count);
        Assert.Equal(result[0].Vector.ToArray(), result[1].Vector.ToArray());
    }

    [Fact]
    public async Task Concurrent_writers_never_leave_a_half_written_entry()
    {
        var sut = Cache(new KeywordEmbedder());

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => sut.GenerateAsync(["shared text", "another shared text"])));

        var read = new KeywordEmbedder();
        var result = await Cache(read).GenerateAsync(["shared text", "another shared text"]);
        Assert.Empty(read.Inputs);
        Assert.Equal(KeywordEmbedder.Dimensions, result[0].Vector.Length);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));              // no stray temp files
    }
}

/// <summary>The whole chain as configured by DI, over real HTTP: redaction, cache, throttle, retry, SDK.</summary>
public sealed class EmbeddingChainTests : IAsyncLifetime
{
    private FakeOpenAiServer _server = null!;
    private readonly string _cacheDir = Directory.CreateTempSubdirectory("chain").FullName;

    public async Task InitializeAsync() => _server = await FakeOpenAiServer.StartAsync(dimensions: 32);
    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_cacheDir, true);
    }

    private IEmbeddingGenerator<string, Embedding<float>> Build(string cacheDir = "", int perMinute = 0)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Chat:Endpoint"] = _server.BaseUrl, ["Chat:ApiKey"] = "k", ["Chat:Model"] = "m",
            ["Embedding:Endpoint"] = _server.BaseUrl, ["Embedding:ApiKey"] = "k", ["Embedding:Model"] = "fake-embed", ["Embedding:Dimensions"] = "32",
            ["Embedding:CacheDirectory"] = cacheDir, ["Embedding:MaxInputsPerMinute"] = perMinute.ToString(),
        }).Build();
        return new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.None))
            .AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices().BuildServiceProvider()
            .GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
    }

    private int ProviderCalls => _server.Requests.Count(r => r.Path == "/v1/embeddings");

    [Fact]
    public async Task With_a_cache_configured_a_repeated_text_costs_exactly_one_provider_request()
    {
        var generator = Build(cacheDir: _cacheDir);

        await generator.GenerateAsync(["how long is the return window"]);
        await generator.GenerateAsync(["how long is the return window"]);

        Assert.Equal(1, ProviderCalls);
    }

    [Fact]
    public async Task Without_a_cache_every_call_reaches_the_provider()
    {
        var generator = Build();

        await generator.GenerateAsync(["same"]);
        await generator.GenerateAsync(["same"]);

        Assert.Equal(2, ProviderCalls);
    }

    [Fact]
    public async Task Redaction_sits_outside_the_cache_so_personal_data_is_never_a_cache_key_or_on_the_wire()
    {
        var generator = Build(cacheDir: _cacheDir);

        await generator.GenerateAsync(["contact jane.doe@example.com about returns"]);
        await generator.GenerateAsync(["contact john.roe@example.org about returns"]);   // different address, same redacted text

        Assert.Equal(1, ProviderCalls);                                                  // both reduced to "contact [EMAIL_1] about returns"
        Assert.All(_server.Requests.Where(r => r.Body is not null), r =>
        {
            Assert.DoesNotContain("jane.doe", r.Body!.Value.GetRawText());
            Assert.DoesNotContain("john.roe", r.Body!.Value.GetRawText());
        });
    }

    [Fact]
    public async Task A_throttle_that_is_configured_does_not_change_results()
    {
        var result = await Build(perMinute: 1000).GenerateAsync(["a b", "c d", "e f"]);
        Assert.Equal(3, result.Count);
        Assert.All(result, e => Assert.Equal(32, e.Vector.Length));
    }
}
