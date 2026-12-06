using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Application;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Memory;

namespace WarehouseAssistant.Eval;

/// <summary>
/// Runs the question set through the real pipeline (same DI registrations as the API, so the redaction layer is in
/// the path too) and produces a report. Uses its own Qdrant collection prefix so eval runs never touch the API's data.
/// </summary>
/// <param name="readEnvironment">False in tests, so a developer's real environment variables cannot change a test's outcome.</param>
public sealed class EvalRunner(string repoRoot, bool readEnvironment = true)
{
    private static readonly int[] StandardKs = [1, 3, 5, 10];

    public async Task<EvalReport> RunAsync(EvalSet set, RunOptions options, Overrides overrides, CancellationToken ct)
    {
        if (options.Store == "memory" && options.NoIngest)
            throw new InvalidOperationException("--no-ingest cannot be combined with --store memory: the in-memory store starts empty on every run.");

        var config = BuildConfiguration(overrides);
        await using var provider = BuildServices(config, options.Store == "memory");

        var rag = provider.GetRequiredService<IOptions<RagOptions>>().Value;
        var embedding = provider.GetRequiredService<IOptions<EmbeddingOptions>>().Value;

        int? chunkCount = null;
        if (!options.NoIngest)
        {
            var ingestion = await provider.GetRequiredService<IngestionService>().IngestAsync(ct);
            chunkCount = ingestion.ChunksTotal;
            Console.WriteLine($"  ingested: {ingestion.ChunksTotal} chunks ({ingestion.ChunksEmbedded} embedded, {ingestion.ChunksUnchanged} unchanged, {ingestion.ChunksDeleted} removed)");
        }

        string? chatModel = null;
        if (options.Answers)
        {
            if (string.IsNullOrWhiteSpace(config["Chat:ApiKey"]))
                throw new InvalidOperationException("--answers needs a chat model key: set Chat__ApiKey in .env.eval or the environment.");
            var chat = provider.GetRequiredService<IOptions<ChatModelOptions>>().Value;
            chatModel = chat.Model;
        }

        var label = LabelFor(options.Label, rag);
        var depth = Math.Max(10, rag.TopK);
        var retrieval = provider.GetRequiredService<RetrievalService>();

        // Warm-up, not timed: the first call pays connection setup (and model load on Ollama), which is not steady-state latency.
        await retrieval.RetrieveAsync(set.Questions[0].Question, ct, depth);

        var results = new List<QuestionResult>();
        var embedMs = new List<double>();
        var searchMs = new List<double>();
        foreach (var (q, index) in set.Questions.Select((q, i) => (q, i)))
        {
            if (index > 0 && options.DelayMs > 0) await Task.Delay(options.DelayMs, ct);

            var r = await retrieval.RetrieveAsync(q.Question, ct, depth);
            var scored = Scoring.Score(q, r.Hits);
            embedMs.Add(r.EmbedMs);
            searchMs.Add(r.SearchMs);
            results.Add(new QuestionResult(q.Id, q.Type, q.Question, q.Answerable, scored.RequirementRanks,
                Scoring.ReciprocalRank(scored.RequirementRanks), scored.Top1Score, scored.Top, null));
        }

        AnswerMetrics? answerMetrics = null;
        if (options.Answers)
        {
            (results, answerMetrics) = await RunAnswersAsync(provider.GetRequiredService<AnswerService>(), set, results, options.DelayMs, ct);
        }

        var report = new EvalReport(
            DateTimeOffset.UtcNow,
            new EvalConfig(label, rag.ChunkSizeTokens, rag.OverlapPercent, rag.MergeSmallSections, rag.TopK, rag.MinScore,
                embedding.Model, embedding.Dimensions, embedding.DocumentPrefix, embedding.QueryPrefix, chatModel, chunkCount, options.Store),
            ComputeRetrieval(results, rag.TopK, depth),
            ComputeDecline(results, rag.MinScore),
            new LatencyMetrics(Metrics.Summarise(embedMs), Metrics.Summarise(searchMs),
                Metrics.Summarise(embedMs.Zip(searchMs, (e, s) => e + s))),
            answerMetrics,
            results);
        return report;
    }

    // ---- answers -----------------------------------------------------------------------------------------------

    private static async Task<(List<QuestionResult>, AnswerMetrics)> RunAnswersAsync(
        AnswerService answers, EvalSet set, List<QuestionResult> results, int delayMs, CancellationToken ct)
    {
        var withAnswers = new List<QuestionResult>();
        foreach (var (q, i) in set.Questions.Select((q, i) => (q, i)))
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            AnswerRow row;
            try
            {
                var o = await answers.AskAsync(q.Question, ct);
                var text = TextNorm.Normalize(o.Result.Answer);
                var cited = o.Result.Citations
                    .Select(c => o.Retrieval.Hits.FirstOrDefault(h => h.Chunk.Id == c.ChunkId)?.Chunk)
                    .Where(c => c is not null)
                    .ToList();

                bool? facts = q.AnswerContains is { Count: > 0 } f
                    ? !o.Result.Declined && f.All(x => text.Contains(TextNorm.Normalize(x)))
                    : null;
                bool? citesEvidence = q.Answerable
                    ? cited.Any(c => q.Requirements.Any(r => Scoring.Satisfies(r, c!)))
                    : null;

                row = new AnswerRow(o.Result.Declined, o.DeclineReason, o.Result.Answer, o.Result.Citations.Select(c => c.Number).ToList(),
                    !o.Result.Declined && o.Result.Citations.Count > 0, facts, citesEvidence, o.InputTokens, o.OutputTokens, o.TotalMs, null);
            }
            catch (Exception ex)
            {
                // A rate-limit or provider error on one question must not discard the rest of a long run.
                row = new AnswerRow(false, null, "", [], false, null, null, null, null, 0, ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine($"  {q.Id}: {row.Error}");
            }
            withAnswers.Add(results[i] with { Answer = row });
        }
        return (withAnswers, ComputeAnswers(withAnswers));
    }

    public static AnswerMetrics ComputeAnswers(IReadOnlyList<QuestionResult> results)
    {
        var ok = results.Where(r => r.Answer is { Error: null }).ToList();
        var answerable = ok.Where(r => r.Answerable).ToList();
        var unanswerable = ok.Where(r => !r.Answerable).ToList();
        var answered = ok.Where(r => !r.Answer!.Declined).ToList();
        var withFacts = answerable.Where(r => r.Answer!.FactsFound is not null).ToList();

        double? Rate(int n, int d) => d == 0 ? null : n / (double)d;
        return new AnswerMetrics(
            ok.Count, results.Count - ok.Count,
            Rate(unanswerable.Count(r => r.Answer!.Declined), unanswerable.Count),
            Rate(answerable.Count(r => !r.Answer!.Declined), answerable.Count),
            Rate(withFacts.Count(r => r.Answer!.FactsFound == true), withFacts.Count),
            Rate(answerable.Count(r => r.Answer!.CitesEvidence == true), answerable.Count),
            Rate(answered.Count(r => r.Answer!.HasValidCitation), answered.Count),
            ok.Where(r => r.Answer!.InputTokens is not null).Select(r => (double)r.Answer!.InputTokens!.Value).DefaultIfEmpty(0).Average(),
            ok.Where(r => r.Answer!.OutputTokens is not null).Select(r => (double)r.Answer!.OutputTokens!.Value).DefaultIfEmpty(0).Average(),
            Metrics.Summarise(ok.Select(r => (double)r.Answer!.TotalMs)),
            answerable.Count, unanswerable.Count);
    }

    // ---- aggregation -------------------------------------------------------------------------------------------

    public static RetrievalMetrics ComputeRetrieval(IReadOnlyList<QuestionResult> results, int topK, int depth)
    {
        var answerable = results.Where(r => r.Answerable).ToList();
        var ks = StandardKs.Append(topK).Where(k => k <= depth).Distinct().OrderBy(k => k).ToList();

        double Hit(QuestionResult r, int k) => Scoring.FoundAt(r.RequirementRanks, k) == r.RequirementRanks.Count ? 1 : 0;
        double Recall(QuestionResult r, int k) => r.RequirementRanks.Count == 0 ? 0 : Scoring.FoundAt(r.RequirementRanks, k) / (double)r.RequirementRanks.Count;
        double Mean(IEnumerable<double> v) { var l = v.ToList(); return l.Count == 0 ? 0 : l.Average(); }

        return new RetrievalMetrics(
            answerable.Count,
            ks.ToDictionary(k => k, k => Mean(answerable.Select(r => Hit(r, k)))),
            ks.ToDictionary(k => k, k => Mean(answerable.Select(r => Recall(r, k)))),
            Mean(answerable.Select(r => r.ReciprocalRank)),
            answerable.GroupBy(r => r.Type).ToDictionary(g => g.Key, g => Mean(g.Select(r => Hit(r, topK)))),
            answerable.GroupBy(r => r.Type).ToDictionary(g => g.Key, g => g.Count()));
    }

    public static DeclineMetrics ComputeDecline(IReadOnlyList<QuestionResult> results, double minScore)
    {
        var unanswerable = results.Where(r => !r.Answerable).ToList();
        var answerable = results.Where(r => r.Answerable).ToList();
        // Hits are ranked best-first, so "no hit at or above MinScore" is exactly "top-1 is below MinScore".
        double Declined(IReadOnlyList<QuestionResult> l) => l.Count == 0 ? 0 : l.Count(r => r.Top1Score < minScore) / (double)l.Count;
        return new DeclineMetrics(unanswerable.Count, Declined(unanswerable), Declined(answerable),
            Metrics.AnalyseThresholds(results.Select(r => (r.Answerable, (double)r.Top1Score)).ToList()));
    }

    // ---- setup -------------------------------------------------------------------------------------------------

    private static string LabelFor(string? given, RagOptions rag)
    {
        var auto = $"c{rag.ChunkSizeTokens}-o{rag.OverlapPercent}-{(rag.MergeSmallSections ? "merge" : "nomerge")}-k{rag.TopK}";
        return string.IsNullOrWhiteSpace(given) ? auto : $"{given}_{auto}";
    }

    internal IConfiguration BuildConfiguration(Overrides ov)
    {
        var defaults = new Dictionary<string, string?>
        {
            // Separate collection: sweeping chunk sizes must never rewrite the API's index.
            ["Qdrant:CollectionPrefix"] = "eval_chunks",
            ["Paths:DocumentsPath"] = Path.Combine(repoRoot, "data", "documents"),
            ["Paths:AuditLogPath"] = Path.Combine(repoRoot, "eval-results", "eval-audit.jsonl"),
            // Repeating a text costs no provider call; sweeps re-embed the same questions and many identical chunks.
            ["Embedding:CacheDirectory"] = Path.Combine(repoRoot, "eval-results", "embedding-cache"),
        };

        var cli = new Dictionary<string, string?>();
        if (ov.ChunkSize is { } c) cli["Rag:ChunkSizeTokens"] = c.ToString();
        if (ov.Overlap is { } o) cli["Rag:OverlapPercent"] = o.ToString();
        if (ov.Merge is { } m) cli["Rag:MergeSmallSections"] = m.ToString();
        if (ov.TopK is { } k) cli["Rag:TopK"] = k.ToString();
        if (ov.MinScore is { } s) cli["Rag:MinScore"] = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (ov.NoCache) cli["Embedding:CacheDirectory"] = "";

        // Same settings file as the API, then .env.eval (git-ignored keys), then real environment variables, then the command line.
        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(repoRoot, "src", "WarehouseAssistant.Api", "appsettings.json"), optional: false)
            .AddInMemoryCollection(defaults)
            .AddInMemoryCollection(EnvFile());
        if (readEnvironment) builder.AddEnvironmentVariables();
        return builder.AddInMemoryCollection(cli).Build();
    }

    /// <summary>Values from the git-ignored .env.eval at the repo root, if present. Never printed.</summary>
    private Dictionary<string, string?> EnvFile()
    {
        var path = Path.Combine(repoRoot, ".env.eval");
        return File.Exists(path) ? DotEnvFile.Load(path) : new Dictionary<string, string?>();
    }

    /// <summary>
    /// One real call to each configured provider, so a wrong endpoint, key, model name or dimension count is found in
    /// seconds, before a long run. Never prints keys. Returns false if anything failed.
    /// </summary>
    public async Task<bool> CheckAsync(Overrides overrides, bool inMemoryStore, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(repoRoot, ".env.eval")))
            Console.WriteLine("note: no .env.eval found, so appsettings defaults and environment variables apply (copy .env.eval.example to .env.eval and fill it in).");

        var config = BuildConfiguration(overrides);
        await using var provider = BuildServices(config, inMemoryStore);
        var ok = true;

        var embedding = provider.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        Console.WriteLine($"embedding: {embedding.Model} at {HostOf(embedding.Endpoint)} (expecting {embedding.Dimensions} dimensions)");
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
                .GenerateAsync(["receiving a damaged shipment"], cancellationToken: ct);
            var dims = result[0].Vector.Length;
            if (dims == embedding.Dimensions)
                Console.WriteLine($"  OK: {dims} dimensions in {sw.ElapsedMilliseconds} ms");
            else
            {
                Console.WriteLine($"  PROBLEM: the model returned {dims} dimensions but Embedding__Dimensions is {embedding.Dimensions}. Set Embedding__Dimensions={dims}.");
                ok = false;
            }
        }
        catch (Exception ex) { Console.WriteLine($"  FAILED: {Describe(ex)}"); ok = false; }

        if (string.IsNullOrWhiteSpace(config["Chat:ApiKey"]))
            Console.WriteLine("chat: skipped (no Chat__ApiKey set; only needed for --answers)");
        else
        {
            var chat = provider.GetRequiredService<IOptions<ChatModelOptions>>().Value;
            Console.WriteLine($"chat: {chat.Model} at {HostOf(chat.Endpoint)}");
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var reply = await provider.GetRequiredService<IChatClient>().GetResponseAsync(
                    "Reply with the single word: ok", new ChatOptions { MaxOutputTokens = 300 }, ct);
                Console.WriteLine($"  OK: replied '{Truncate(reply.Text.Trim(), 40)}' in {sw.ElapsedMilliseconds} ms" +
                                  (reply.Usage is { } u ? $" ({u.InputTokenCount} in / {u.OutputTokenCount} out tokens)" : ""));
            }
            catch (Exception ex) { Console.WriteLine($"  FAILED: {Describe(ex)}"); ok = false; }
        }

        if (inMemoryStore) Console.WriteLine("vector store: in-memory (nothing to check)");
        else
        {
            var qdrant = provider.GetRequiredService<IOptions<QdrantOptions>>().Value;
            Console.WriteLine($"vector store: Qdrant at {qdrant.Host}:{qdrant.GrpcPort}");
            try
            {
                await provider.GetRequiredService<IVectorStore>().EnsureReadyAsync(ct);
                Console.WriteLine("  OK");
            }
            catch (Exception ex) { Console.WriteLine($"  FAILED: {Describe(ex)}"); ok = false; }
        }
        return ok;
    }

    private static string HostOf(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? u.Host : "(invalid endpoint)";
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    // Provider errors can echo request details, so report the type and status, not the whole message or any headers.
    private static string Describe(Exception ex) => ex switch
    {
        System.ClientModel.ClientResultException c => $"HTTP {c.Status} from the provider (check the endpoint, model name and key)",
        AggregateException => "could not reach the endpoint (retries exhausted)",
        _ => ex.GetType().Name,
    };

    internal static ServiceProvider BuildServices(IConfiguration config, bool inMemoryStore)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddSimpleConsole(o => o.SingleLine = true));
        services.AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices();
        // Last registration wins: swap Qdrant for exact in-process search. The Qdrant client is registered lazily and never created.
        if (inMemoryStore) services.AddSingleton<IVectorStore, InMemoryVectorStore>();
        return services.BuildServiceProvider();
    }
}
