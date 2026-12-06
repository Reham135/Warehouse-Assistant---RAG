using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WarehouseAssistant.Tests;

public sealed record RecordedRequest(string Method, string Path, JsonElement? Body);

/// <summary>
/// A tiny OpenAI-compatible server (embeddings, chat completions, model list) running inside the test process.
/// It lets the REAL OpenAI client, the redaction decorators and the eval runner run end to end over real HTTP with no
/// external service. It honours <c>encoding_format</c> because the OpenAI .NET SDK requests base64 embeddings.
/// Embeddings are bag-of-words over a shared vocabulary, like <see cref="KeywordEmbedder"/>: good for plumbing, silent on quality.
/// </summary>
public sealed class FakeOpenAiServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Dictionary<string, int> _vocabulary = new();
    private readonly object _gate = new();
    private readonly int _dimensions;

    public string BaseUrl { get; }
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();
    public string ChatReply { get; set; } = "Fourteen days [1].";
    /// <summary>Respond 403 to the next N embedding requests, then behave normally (models an intermittently failing provider).</summary>
    public int ForbidNextEmbeddings { get => _forbidRemaining; set => _forbidRemaining = value; }
    /// <summary>Respond 403 to every embedding request.</summary>
    public bool AlwaysForbidEmbeddings { get; set; }
    private int _forbidRemaining;

    private FakeOpenAiServer(WebApplication app, string baseUrl, int dimensions)
    {
        _app = app;
        BaseUrl = baseUrl;
        _dimensions = dimensions;
    }

    public static async Task<FakeOpenAiServer> StartAsync(int dimensions = 2048)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();

        FakeOpenAiServer? self = null;   // handlers need the instance, which needs the bound address: wire after start
        app.MapGet("/v1/models", (HttpContext c) => { self!.Record(c, null); return Results.Json(new { @object = "list", data = Array.Empty<object>() }); });
        Task OnEmbeddings(HttpContext c) => Guard(c, () => self!.Embeddings(c));
        Task OnChat(HttpContext c) => Guard(c, () => self!.Chat(c));
        app.MapPost("/v1/embeddings", OnEmbeddings);
        app.MapPost("/v1/chat/completions", OnChat);

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new FakeOpenAiServer(app, address.TrimEnd('/') + "/v1", dimensions);
        return self;
    }

    /// <summary>A bug in the fake must be loud, not an empty 500 that looks like a client problem.</summary>
    private static async Task Guard(HttpContext context, Func<Task<IResult>> handler)
    {
        IResult result;
        try { result = await handler(); }
        catch (Exception ex) { result = Results.Text("FAKE SERVER ERROR: " + ex, statusCode: 500); }
        // A lambda taking only HttpContext is a raw RequestDelegate and its return value is discarded (ASP0016): execute explicitly.
        await result.ExecuteAsync(context);
    }

    private async Task<JsonElement?> ReadBody(HttpContext c)
    {
        using var doc = await JsonDocument.ParseAsync(c.Request.Body);
        var body = doc.RootElement.Clone();
        Record(c, body);
        return body;
    }

    private void Record(HttpContext c, JsonElement? body) => Requests.Enqueue(new RecordedRequest(c.Request.Method, c.Request.Path, body));

    private async Task<IResult> Embeddings(HttpContext c)
    {
        var body = (await ReadBody(c))!.Value;
        if (AlwaysForbidEmbeddings || Interlocked.Decrement(ref _forbidRemaining) >= 0)
            return Results.Json(new { error = new { code = 403, message = "The caller does not have permission", status = "PERMISSION_DENIED" } }, statusCode: 403);
        Interlocked.Exchange(ref _forbidRemaining, 0);   // do not let the counter drift below zero
        var inputs = body.GetProperty("input") is { ValueKind: JsonValueKind.Array } arr
            ? arr.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
            : [body.GetProperty("input").GetString() ?? ""];
        var base64 = body.TryGetProperty("encoding_format", out var f) && f.GetString() == "base64";

        var data = inputs.Select((text, i) =>
        {
            var vector = Embed(text);
            object embedding = base64 ? Convert.ToBase64String(vector.SelectMany(BitConverter.GetBytes).ToArray()) : vector;
            return new { @object = "embedding", index = i, embedding };
        }).ToList();

        var model = body.TryGetProperty("model", out var m) ? m.GetString() : "fake";
        return Results.Json(new { @object = "list", data, model, usage = new { prompt_tokens = inputs.Sum(t => t.Length / 4), total_tokens = inputs.Sum(t => t.Length / 4) } });
    }

    private async Task<IResult> Chat(HttpContext c)
    {
        var body = (await ReadBody(c))!.Value;
        var model = body.TryGetProperty("model", out var m) ? m.GetString() : "fake";

        // Scripted failures first: a provider that is rate-limiting or overloaded.
        if (_chatFailures.TryDequeue(out var failure))
        {
            if (failure.RetryAfterSeconds is { } s) c.Response.Headers["Retry-After"] = s.ToString();
            return Results.Text(failure.Body ?? $"{{\"error\":{{\"code\":{failure.Status},\"message\":\"scripted failure\"}}}}", "application/json", statusCode: failure.Status);
        }

        // Then scripted replies; with none queued, the fixed ChatReply.
        var step = _chatScript.TryDequeue(out var scripted) ? scripted : new ScriptedReply(ChatReply, null);
        object message = step.ToolCalls is { Count: > 0 } calls
            ? new
            {
                role = "assistant",
                content = (string?)null,
                tool_calls = calls.Select((t, i) => new { id = t.Id ?? $"call_{i + 1}", type = "function", function = new { name = t.Name, arguments = t.ArgumentsJson }, }).ToArray(),
            }
            : new { role = "assistant", content = (string?)step.Text, tool_calls = (object?)null };
        return Results.Json(new
        {
            id = "chatcmpl-fake", @object = "chat.completion", created = 1, model,
            choices = new[] { new { index = 0, message, finish_reason = step.ToolCalls is { Count: > 0 } ? "tool_calls" : "stop" } },
            usage = new { prompt_tokens = 120, completion_tokens = 7, total_tokens = 127 },
        });
    }

    // ---- scripting the model ---------------------------------------------------------------------------------------------

    public sealed record ScriptedToolCall(string Name, string ArgumentsJson, string? Id = null);
    private sealed record ScriptedReply(string? Text, IReadOnlyList<ScriptedToolCall>? ToolCalls);
    private sealed record ScriptedFailure(int Status, int? RetryAfterSeconds, string? Body);

    private readonly ConcurrentQueue<ScriptedReply> _chatScript = new();
    private readonly ConcurrentQueue<ScriptedFailure> _chatFailures = new();

    /// <summary>The model's next reply is plain text.</summary>
    public FakeOpenAiServer ThenSay(string text) { _chatScript.Enqueue(new ScriptedReply(text, null)); return this; }

    /// <summary>The model's next reply asks for one or more tools to be run.</summary>
    public FakeOpenAiServer ThenCall(params ScriptedToolCall[] calls) { _chatScript.Enqueue(new ScriptedReply(null, calls)); return this; }

    /// <summary>The next <paramref name="count"/> chat requests fail with this status (429, 503, ...), then it behaves normally.</summary>
    public FakeOpenAiServer ThenFail(int count, int status, int? retryAfterSeconds = null, string? body = null)
    {
        for (var i = 0; i < count; i++) _chatFailures.Enqueue(new ScriptedFailure(status, retryAfterSeconds, body));
        return this;
    }

    public int ChatRequests => Requests.Count(r => r.Path == "/v1/chat/completions");

    /// <summary>Forget recorded requests AND anything scripted but never consumed, so one test cannot leak replies into the next.</summary>
    public void Reset()
    {
        while (Requests.TryDequeue(out _)) { }
        while (_chatScript.TryDequeue(out _)) { }
        while (_chatFailures.TryDequeue(out _)) { }
    }

    private float[] Embed(string text)
    {
        var v = new float[_dimensions];
        foreach (System.Text.RegularExpressions.Match w in System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+"))
        {
            int index;
            lock (_gate)
            {
                if (!_vocabulary.TryGetValue(w.Value, out index)) _vocabulary[w.Value] = index = _vocabulary.Count;
            }
            if (index < _dimensions) v[index] += 1f;
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm == 0 ? v : v.Select(x => x / norm).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
