using Microsoft.Extensions.Configuration;
using WarehouseAssistant.Eval;

RunOptions options;
try { options = RunOptions.Parse(args); }
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(RunOptions.Usage);
    return 2;
}

if (options.Help) { Console.WriteLine(RunOptions.Usage); return 0; }

var repoRoot = FindRepoRoot();
var outDir = Path.GetFullPath(options.OutDir ?? Path.Combine(repoRoot, "eval-results"));

if (options.Compare is { } pair)
{
    Console.WriteLine(ReportRenderer.RenderComparison(EvalReport.Load(pair.Before), EvalReport.Load(pair.After)));
    return 0;
}

if (options.CompareAgent is { } agentFiles)
{
    Console.WriteLine(AgentCompare.Render(agentFiles.Select(AgentCompare.Load).ToList()));
    return 0;
}

if (options.Check)
{
    using var checkCts = new CancellationTokenSource();
    return await new EvalRunner(repoRoot).CheckAsync(options.Overrides, options.Store == "memory", checkCts.Token) ? 0 : 1;
}

if (options.Agent) return await RunAgentEvalAsync(options, repoRoot, outDir);

var questionsPath = options.QuestionsPath ?? Path.Combine(repoRoot, "data", "eval", "questions.json");
var set = EvalSet.Load(questionsPath);
var problems = set.Validate(Path.Combine(repoRoot, "data", "documents"));
if (problems.Count > 0)
{
    Console.Error.WriteLine($"Question set is invalid ({problems.Count} problems):");
    foreach (var p in problems) Console.Error.WriteLine("  - " + p);
    return 2;
}

var byType = string.Join(", ", set.Questions.GroupBy(q => q.Type).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));
Console.WriteLine($"Question set OK: {set.Questions.Count} questions ({byType})");
if (options.ValidateOnly) return 0;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var runner = new EvalRunner(repoRoot);
    var reports = new List<EvalReport>();
    foreach (var overrides in options.ExpandSweep())
    {
        Console.WriteLine();
        Console.WriteLine("Running...");
        var report = await runner.RunAsync(set, options, overrides, cts.Token);
        reports.Add(report);
        Console.WriteLine(ReportRenderer.Render(report));
        Console.WriteLine($"saved: {report.Save(outDir)}");
    }

    if (reports.Count > 1) Console.WriteLine(ReportRenderer.RenderSweepSummary(reports));
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}
catch (Exception ex)
{
    // Partial retrieval numbers would be misleading, so a provider/store failure aborts the run.
    Console.Error.WriteLine($"Evaluation aborted: {ex.GetType().Name}: {ex.Message}");
    Console.Error.WriteLine("Is Qdrant reachable and are the Embedding__* settings correct? (try /health/ready on the API, or see the README)");
    return 1;
}

static async Task<int> RunAgentEvalAsync(RunOptions options, string repoRoot, string outDir)
{
    var path = options.QuestionsPath ?? Path.Combine(repoRoot, "data", "eval", "agent-questions.json");
    var set = AgentEvalSet.Load(path);
    var docs = Directory.GetFiles(Path.Combine(repoRoot, "data", "documents"), "*.md").Select(Path.GetFileName).OfType<string>().ToHashSet();
    var problems = set.Validate(docs);
    if (problems.Count > 0)
    {
        Console.Error.WriteLine($"Agent question set is invalid ({problems.Count} problems):");
        foreach (var p in problems) Console.Error.WriteLine("  - " + p);
        return 2;
    }
    Console.WriteLine($"Agent question set OK: {set.Questions.Count} questions ({string.Join(", ", set.Questions.GroupBy(q => q.Category).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))})");
    if (options.Only is { } only)
    {
        var unknown = only.Where(id => set.Questions.All(q => q.Id != id)).ToList();
        if (unknown.Count > 0) { Console.Error.WriteLine($"--only names unknown question id(s): {string.Join(", ", unknown)}"); return 2; }
        set = new AgentEvalSet { Version = set.Version, Questions = set.Questions.Where(q => only.Contains(q.Id)).ToList() };
        Console.WriteLine($"Only {set.Questions.Count} question(s): {string.Join(", ", set.Questions.Select(q => q.Id))}");
    }


    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try
    {
        var runner = new AgentEvalRunner(repoRoot);
        if (options.ValidateOnly)
        {
            // Dry run: no model. Proves every expected value can be read from the database, and prints what will be required.
            var config = new EvalRunner(repoRoot).BuildConfiguration(options.Overrides);
            var cs = config.GetConnectionString("Warehouse");
            if (string.IsNullOrWhiteSpace(cs)) { Console.Error.WriteLine("Set ConnectionStrings__Warehouse to validate against the database."); return 2; }
            var facts = await AgentEvalRunner.ResolveFactsAsync(set, cs, cts.Token);
            foreach (var q in set.Questions)
                Console.WriteLine($"  {q.Id,-4} {q.Category,-7} -> {(facts[q.Id].Count == 0 ? "(no facts)" : string.Join(" | ", facts[q.Id]))}");
            return 0;
        }

        Console.WriteLine("Running the agent...");
        var report = await runner.RunAsync(set, options, cts.Token);
        Console.WriteLine(AgentEvalRunner.Render(report));
        Console.WriteLine($"saved: {report.Save(outDir)}");
        return 0;
    }
    catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Agent evaluation aborted: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

static string FindRepoRoot()
{
    foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WarehouseAssistant.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
    }
    throw new DirectoryNotFoundException("Could not find the repository root (WarehouseAssistant.sln). Run from inside the repo.");
}
