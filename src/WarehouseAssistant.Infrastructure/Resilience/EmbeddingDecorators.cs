using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace WarehouseAssistant.Infrastructure.Resilience;

/// <summary>
/// Keeps outgoing embedding volume under a per-minute budget by waiting before a call when the budget is spent.
/// Counts INPUTS, not HTTP calls, because that is how at least one free tier meters usage (a batch of 32 counts as 32).
/// A batch larger than the whole budget is split into budget-sized calls. Calls are serialised while waiting.
///
/// The budget is shared by every generator created with the same <c>scope</c> (model + host) in this process, because a
/// provider meters the account, not the object: an eval sweep builds a new service provider per configuration and each
/// of those must draw on the same allowance. It cannot see other processes. First creation of a scope fixes its limit.
/// </summary>
public sealed class ThrottlingEmbeddingGenerator : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    private sealed class Budget(int max, TimeSpan window)
    {
        private readonly Queue<(DateTimeOffset At, int Count)> _sent = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _inWindow;

        public int Max { get; } = max;

        public async Task ReserveAsync(int count, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                while (true)
                {
                    var now = DateTimeOffset.UtcNow;
                    while (_sent.Count > 0 && now - _sent.Peek().At >= window) _inWindow -= _sent.Dequeue().Count;

                    if (_inWindow + count <= Max)
                    {
                        _sent.Enqueue((now, count));
                        _inWindow += count;
                        return;
                    }
                    var wait = _sent.Peek().At + window - now;
                    await Task.Delay(wait > TimeSpan.Zero ? wait + TimeSpan.FromMilliseconds(20) : TimeSpan.FromMilliseconds(20), ct);
                }
            }
            finally { _gate.Release(); }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Budget> Shared = new();
    private readonly Budget _budget;

    /// <param name="scope">Generators with the same scope share one budget. Null = a private budget (used by tests).</param>
    public ThrottlingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, int maxInputsPerWindow,
        TimeSpan? window = null, string? scope = null) : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInputsPerWindow, 1);
        var w = window ?? TimeSpan.FromMinutes(1);
        _budget = scope is null ? new Budget(maxInputsPerWindow, w) : Shared.GetOrAdd(scope, _ => new Budget(maxInputsPerWindow, w));
    }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var all = values.ToList();
        var combined = new GeneratedEmbeddings<Embedding<float>>(all.Count);
        foreach (var part in all.Chunk(_budget.Max))
        {
            await _budget.ReserveAsync(part.Length, cancellationToken);
            combined.AddRange(await base.GenerateAsync(part, options, cancellationToken));
        }
        return combined;
    }
}

/// <summary>
/// Stores embeddings on disk keyed by hash of (model, text), so repeating a text costs no provider call. Intended for
/// evaluation sweeps, where the same questions and many identical chunks are embedded again and again, and for
/// staying inside free-tier limits. Misses are sent as ONE batch, preserving order.
///
/// Sits below the redaction layer, so it only ever sees (and keys on) already-redacted text.
/// Not safe against a provider that silently changes what a model name means: delete the directory if that happens.
/// </summary>
public sealed class CachingEmbeddingGenerator : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    private readonly string _directory;
    private readonly string _scope;

    /// <param name="scope">Anything that should separate caches: at least the model name and endpoint host.</param>
    public CachingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, string directory, string scope) : base(inner)
    {
        _directory = directory;
        _scope = scope;
        Directory.CreateDirectory(directory);
    }

    public int Hits { get; private set; }
    public int Misses { get; private set; }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        var found = new Embedding<float>?[inputs.Count];
        var missing = new List<int>();

        for (var i = 0; i < inputs.Count; i++)
        {
            if (TryRead(inputs[i]) is { } vector) { found[i] = new Embedding<float>(vector); Hits++; }
            else missing.Add(i);
        }

        if (missing.Count > 0)
        {
            var fresh = await base.GenerateAsync(missing.Select(i => inputs[i]).ToList(), options, cancellationToken);
            if (fresh.Count != missing.Count)
                throw new InvalidOperationException($"Provider returned {fresh.Count} embeddings for {missing.Count} inputs.");
            for (var k = 0; k < missing.Count; k++)
            {
                found[missing[k]] = fresh[k];
                Write(inputs[missing[k]], fresh[k].Vector);
                Misses++;
            }
        }
        return new GeneratedEmbeddings<Embedding<float>>(found.Select(e => e!));
    }

    private string PathFor(string text) =>
        Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_scope}\n{text}"))).ToLowerInvariant() + ".f32");

    private float[]? TryRead(string text)
    {
        var path = PathFor(text);
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            // A truncated or foreign file is a miss, not an error: it will simply be overwritten.
            return bytes.Length == 0 || bytes.Length % sizeof(float) != 0 ? null : MemoryMarshal.Cast<byte, float>(bytes).ToArray();
        }
        catch (IOException) { return null; }
    }

    private void Write(string text, ReadOnlyMemory<float> vector)
    {
        var path = PathFor(text);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, MemoryMarshal.AsBytes(vector.Span).ToArray());
        File.Move(temp, path, overwrite: true);   // atomic enough: readers never see a half-written file
    }
}
