using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Infrastructure;
using WarehouseAssistant.Infrastructure.Tools;

namespace WarehouseAssistant.Eval;

public sealed record AttemptResult(string QuestionId, string Category, int Run, Attempt Attempt, Checks Checks, bool Passed);

public sealed record AgentEvalSummary(
    int Attempts, int Answered, int Passed, double PassRate, double PassLow, double PassHigh,
    double PassRateOfAnswered, double? ToolsRate, double? ArgsRate, double? FactsRate, double? RouteRate, double? CitationRate,
    int ToolFailures, int Incomplete, int ProviderErrors, int OtherErrors,
    double LatencyP50Ms, double LatencyP95Ms, double MeanToolCalls, double MeanInputTokens, double MeanOutputTokens,
    int QuestionsWithUnstableTools);

public sealed record AgentEvalReport(
    string Label, string Model, DateTimeOffset RunAt, int Repeats, int QuestionCount, int DelayMs,
    AgentEvalSummary Summary, IReadOnlyDictionary<string, AgentEvalSummary> ByCategory, IReadOnlyList<AttemptResult> Results)
{
    public string Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"agent-{RunAt:yyyyMMdd-HHmmss}-{Label}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }
}

/// <summary>
/// Runs the Phase 2 question set through the real agent (real model, real SQL Server, the real policy documents) and scores
/// each attempt against ground truth read from the database itself. See <see cref="AgentScoring"/> for what is checked.
/// </summary>
public sealed class AgentEvalRunner(string repoRoot, bool readEnvironment = true)
{
    /// <summary>
    /// Runs every expected call against the database and returns, per question, the facts the answer must contain.
    /// Needs only the database (no model), so it is also the dry-run that proves the question file is consistent with the data.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, List<string>>> ResolveFactsAsync(AgentEvalSet set, string connectionString, CancellationToken ct)
    {
        var tools = new WarehouseTools(connectionString).CreateTools().ToDictionary(t => t.Name);
        var cache = new Dictionary<string, JsonElement>();
        var resolved = new Dictionary<string, List<string>>();

        foreach (var q in set.Questions)
        {
            var facts = new List<string>();
            foreach (var f in q.Facts)
            {
                if (f.Literal is not null) { facts.Add(f.Literal); continue; }

                var call = q.Calls[f.Call!.Value];
                var key = call.Tool + "|" + JsonSerializer.Serialize(call.Args);
                if (!cache.TryGetValue(key, out var root))
                {
                    var args = new AIFunctionArguments((call.Args ?? []).ToDictionary(a => a.Key, a => (object?)ToClr(a.Value)));
                    var result = await tools[call.Tool].InvokeAsync(args, ct);
                    root = JsonSerializer.SerializeToElement(result, AIJsonUtilities.DefaultOptions);
                    cache[key] = root;
                }
                var value = AgentScoring.ReadPath(root, f.Path!)
                    ?? throw new InvalidDataException($"{q.Id}: path '{f.Path}' found nothing in the result of {call.Tool}. The question file and the database disagree.");
                facts.Add(value);
            }
            resolved[q.Id] = facts;
        }
        return resolved;
    }

    private static object? ToClr(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!.StartsWith("contains:", StringComparison.Ordinal) ? e.GetString()!["contains:".Length..] : e.GetString(),
        JsonValueKind.Number => e.TryGetInt32(out var i) ? i : e.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public async Task<AgentEvalReport> RunAsync(AgentEvalSet set, RunOptions options, CancellationToken ct)
    {
        var runner = new EvalRunner(repoRoot, readEnvironment);
        var config = runner.BuildConfiguration(options.Overrides);
        var connection = config.GetConnectionString("Warehouse");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("--agent needs the demo database: set ConnectionStrings__Warehouse in .env.eval or the environment (see the README, Phase 2).");
        if (string.IsNullOrWhiteSpace(config["Chat:ApiKey"]))
            throw new InvalidOperationException("--agent needs a chat model key: set Chat__ApiKey in .env.eval or the environment.");

        Console.WriteLine("  resolving expected facts from the database...");
        var facts = await ResolveFactsAsync(set, connection, ct);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Error).AddSimpleConsole(o => o.SingleLine = true));
        services.AddWarehouseAssistantOptions(config).AddWarehouseAssistantServices().AddWarehouseAgent(config);
        services.AddSingleton<Application.IVectorStore, Infrastructure.Memory.InMemoryVectorStore>();   // exact search; no Qdrant needed
        await using var provider = services.BuildServiceProvider();

        var ingestion = await provider.GetRequiredService<IngestionService>().IngestAsync(ct);
        Console.WriteLine($"  ingested: {ingestion.ChunksTotal} chunks ({ingestion.ChunksEmbedded} embedded, {ingestion.ChunksUnchanged} cached)");

        var agent = provider.GetService<AgentService>() ?? throw new InvalidOperationException("The agent is not configured.");
        var agentOptions = provider.GetRequiredService<IOptions<AgentOptions>>().Value;
        var chatOptions = provider.GetRequiredService<IOptions<ChatModelOptions>>().Value;
        var model = string.IsNullOrWhiteSpace(agentOptions.Model) ? chatOptions.Model : agentOptions.Model;
        var label = options.Label ?? model.Replace('/', '_');

        var results = new List<AttemptResult>();
        var total = set.Questions.Count * options.Repeats;
        var n = 0;
        for (var run = 1; run <= options.Repeats; run++)
        {
            foreach (var q in set.Questions)
            {
                ct.ThrowIfCancellationRequested();
                n++;
                var attempt = await AskAsync(agent, q, ct);
                var checks = AgentScoring.Evaluate(q, facts[q.Id], attempt);
                var passed = checks.Passed(attempt);
                results.Add(new AttemptResult(q.Id, q.Category, run, attempt, checks, passed));
                Console.WriteLine($"  [{n}/{total}] {q.Id} {(passed ? "pass" : "FAIL")} {attempt.TotalMs / 1000.0:0.0}s {(attempt.Answered ? string.Join(",", attempt.Calls.Select(c => c.Tool)) : attempt.Error)}");
                if (options.DelayMs > 0 && n < total) await Task.Delay(options.DelayMs, ct);
            }
        }

        var byCategory = results.GroupBy(r => r.Category).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => Summarise(g.ToList()));
        return new AgentEvalReport(label, model, DateTimeOffset.UtcNow, options.Repeats, set.Questions.Count, options.DelayMs, Summarise(results), byCategory, results);
    }

    private static async Task<Attempt> AskAsync(AgentService agent, AgentQuestion q, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var o = await agent.AskAsync(q.Question, ct);
            return new Attempt(o.Answer, o.Route,
                o.ToolCalls.Select(t => new ObservedCall(t.Name, t.ArgumentsJson, t.Ok)).ToList(),
                o.PolicyCitations.Select(c => c.Chunk.DocumentPath).Distinct().ToList(),
                null, o.TotalMs, o.InputTokens, o.OutputTokens);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var kind = ex switch
            {
                AgentToolFailureException => "tool-failure",
                AgentIncompleteException => "incomplete",
                System.ClientModel.ClientResultException c => $"provider-{c.Status}",
                _ => ex.GetType().Name,
            };
            var detail = ex is AgentIncompleteException ? $"{kind}: {ex.Message}" : kind;
            return new Attempt(null, null, [], [], detail, sw.ElapsedMilliseconds, null, null);
        }
    }

    public static AgentEvalSummary Summarise(IReadOnlyList<AttemptResult> rs)
    {
        var answered = rs.Where(r => r.Attempt.Answered).ToList();
        var passed = rs.Count(r => r.Passed);
        var (lo, hi) = AgentScoring.Wilson(passed, rs.Count);

        double? Rate(Func<Checks, bool?> pick)
        {
            var applicable = answered.Select(r => pick(r.Checks)).Where(v => v is not null).ToList();
            return applicable.Count == 0 ? null : applicable.Count(v => v == true) / (double)applicable.Count;
        }

        static double Percentile(List<double> sorted, double p) => sorted.Count == 0 ? 0 : sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(p * sorted.Count) - 1)];
        var lat = answered.Select(r => (double)r.Attempt.TotalMs).Order().ToList();

        // Does the same question get the same tools every time? Only meaningful with repeats.
        // Only attempts that answered count: a failed attempt made no calls, which is an outage, not a different decision.
        var unstable = rs.Where(r => r.Attempt.Answered).GroupBy(r => r.QuestionId)
            .Count(g => g.Count() > 1 && g.Select(r => string.Join(",", r.Attempt.Calls.Where(c => c.Ok).Select(c => c.Tool).Order())).Distinct().Count() > 1);

        return new AgentEvalSummary(
            rs.Count, answered.Count, passed, rs.Count == 0 ? 0 : passed / (double)rs.Count, lo, hi,
            answered.Count == 0 ? 0 : answered.Count(r => r.Passed) / (double)answered.Count,
            Rate(c => c.ToolsRight), Rate(c => c.ArgsRight), Rate(c => c.FactsRight), Rate(c => c.RouteRight), Rate(c => c.CitationRight),
            rs.Count(r => r.Attempt.Error?.StartsWith("tool-failure") == true),
            rs.Count(r => r.Attempt.Error?.StartsWith("incomplete") == true),
            rs.Count(r => r.Attempt.Error?.StartsWith("provider-") == true),
            rs.Count(r => r.Attempt.Error is not null && !r.Attempt.Error.StartsWith("tool-failure") && !r.Attempt.Error.StartsWith("incomplete") && !r.Attempt.Error.StartsWith("provider-")),
            Percentile(lat, 0.5), Percentile(lat, 0.95),
            answered.Count == 0 ? 0 : answered.Average(r => r.Attempt.Calls.Count),
            answered.Where(r => r.Attempt.InputTokens is not null).Select(r => (double)r.Attempt.InputTokens!.Value).DefaultIfEmpty(0).Average(),
            answered.Where(r => r.Attempt.OutputTokens is not null).Select(r => (double)r.Attempt.OutputTokens!.Value).DefaultIfEmpty(0).Average(),
            unstable);
    }

    public static string Render(AgentEvalReport r)
    {
        static string Pct(double? v) => v is null ? "n/a" : $"{v.Value * 100:0}%";
        var s = r.Summary;
        var sb = new StringBuilder();
        sb.AppendLine($"Agent evaluation: {r.Label}  (model {r.Model}, {r.QuestionCount} questions x {r.Repeats} run(s) = {s.Attempts} attempts)");
        sb.AppendLine();
        sb.AppendLine($"  Passed all checks:        {s.Passed}/{s.Attempts} = {Pct(s.PassRate)}   (95% interval {Pct(s.PassLow)} to {Pct(s.PassHigh)})");
        sb.AppendLine($"  Of attempts that answered: {Pct(s.PassRateOfAnswered)}   ({s.Answered} answered, {s.Attempts - s.Answered} errors)");
        sb.AppendLine($"  Right tools {Pct(s.ToolsRate)} | right arguments {Pct(s.ArgsRate)} | facts in answer {Pct(s.FactsRate)} | right route {Pct(s.RouteRate)} | policy cited {Pct(s.CitationRate)}");
        sb.AppendLine($"  Errors: tool failure {s.ToolFailures}, incomplete {s.Incomplete}, provider {s.ProviderErrors}, other {s.OtherErrors}");
        sb.AppendLine($"  Latency p50 {s.LatencyP50Ms / 1000:0.0}s, p95 {s.LatencyP95Ms / 1000:0.0}s | tool calls per answer {s.MeanToolCalls:0.0} | tokens in/out {s.MeanInputTokens:0}/{s.MeanOutputTokens:0}");
        if (r.Repeats > 1) sb.AppendLine($"  Questions where repeats chose different tools: {s.QuestionsWithUnstableTools}");
        sb.AppendLine();
        sb.AppendLine("  By category:");
        sb.AppendLine("    category   attempts  passed   tools  args  facts  route  cited");
        foreach (var (cat, c) in r.ByCategory)
            sb.AppendLine($"    {cat,-9} {c.Attempts,8} {c.Passed,7}  {Pct(c.ToolsRate),5} {Pct(c.ArgsRate),5} {Pct(c.FactsRate),6} {Pct(c.RouteRate),6} {Pct(c.CitationRate),6}");

        var failed = r.Results.Where(x => !x.Passed).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"  Failures ({failed.Count}):");
            foreach (var f in failed)
                sb.AppendLine($"    {f.QuestionId} run {f.Run}: {string.Join("; ", f.Checks.Problems)}");
        }
        sb.AppendLine();
        sb.AppendLine("  Caveat: a small question set written by one person against invented data; one model; free tier. Read the interval, not just the percentage.");
        return sb.ToString();
    }
}
