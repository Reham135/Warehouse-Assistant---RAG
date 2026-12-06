using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using WarehouseAssistant.Application.Audit;

namespace WarehouseAssistant.Tests;

/// <summary>
/// Deterministic bag-of-words embedder: one dimension per distinct word, L2-normalised.
/// Texts that share words get higher cosine similarity, which is enough to test retrieval plumbing
/// (ranking, k, thresholds, prefixes) without a real model. It says nothing about real embedding quality.
/// </summary>
public sealed partial class KeywordEmbedder : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 4096;   // vocabulary capacity; far more than any test uses
    public List<string> Inputs { get; } = new();

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        Inputs.AddRange(list);
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list.Select(v => new Embedding<float>(Embed(v)))));
    }

    // word -> dimension, assigned on first sight. Collision-free (hashing collided and produced a flaky false similarity),
    // and consistent because documents and queries are embedded by the same instance within a test.
    private readonly Dictionary<string, int> _vocabulary = new();

    public float[] Embed(string text)
    {
        var v = new float[Dimensions];
        foreach (Match m in Word().Matches(text.ToLowerInvariant()))
        {
            if (!_vocabulary.TryGetValue(m.Value, out var index))
                _vocabulary[m.Value] = index = _vocabulary.Count;
            v[index] += 1f;
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm == 0 ? v : v.Select(x => x / norm).ToArray();
    }

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

public sealed class FakeChatClient(string reply, UsageDetails? usage = null) : IChatClient
{
    public int Calls { get; private set; }
    public List<ChatMessage> LastMessages { get; private set; } = new();
    public ChatOptions? LastOptions { get; private set; }
    public Exception? Throw { get; set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        LastMessages = messages.ToList();
        LastOptions = options;
        if (Throw is not null) throw Throw;
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { Usage = usage });
    }

    public int StreamingCalls { get; private set; }

    // Streaming is out of scope for Phase 1, but the redaction layer must still cover it: a pass-through would be a bypass.
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StreamingCalls++;
        LastMessages = messages.ToList();
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, reply);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

public sealed class InMemoryAuditLog : IAuditLog
{
    public List<AuditRecord> Records { get; } = new();
    public bool ThrowOnWrite { get; set; }

    public Task WriteAsync(AuditRecord record, CancellationToken ct)
    {
        if (ThrowOnWrite) throw new IOException("disk full");
        Records.Add(record);
        return Task.CompletedTask;
    }
}
