using System.Text;
using System.Text.Json;

namespace WarehouseAssistant.Eval;

/// <summary>Side-by-side comparison of saved agent reports (one per candidate model).</summary>
public static class AgentCompare
{
    public static AgentEvalReport Load(string path) =>
        JsonSerializer.Deserialize<AgentEvalReport>(File.ReadAllText(path))
        ?? throw new InvalidDataException($"{path} is not an agent evaluation report.");

    /// <summary>
    /// Compares reports on the questions they ALL contain (so a 6-question screening run can sit beside a full run fairly).
    /// The column that matters most is "wrong when answered": a model that is often unavailable is a different problem from
    /// a model that answers wrongly, and the raw pass rate mixes the two.
    /// </summary>
    public static string Render(IReadOnlyList<AgentEvalReport> reports)
    {
        if (reports.Count < 2) throw new ArgumentException("Give at least two reports to compare.");

        var common = reports.Select(r => r.Results.Select(x => x.QuestionId).ToHashSet())
            .Aggregate((a, b) => { a.IntersectWith(b); return a; });
        if (common.Count == 0) return "The reports have no question in common, so they cannot be compared.";

        var rows = reports.Select(r =>
        {
            var rs = r.Results.Where(x => common.Contains(x.QuestionId)).ToList();
            return (Report: r, Results: rs, S: AgentEvalRunner.Summarise(rs));
        }).ToList();

        static string Pct(double? v) => v is null ? "n/a" : $"{v.Value * 100:0}%";
        var sb = new StringBuilder();
        sb.AppendLine($"Agent comparison on {common.Count} common question(s): {string.Join(", ", common.Order())}");
        sb.AppendLine();
        sb.AppendLine("  model / label                          attempts  passed  rate (95% interval)   answered  wrong-when-answered  unavailable");
        foreach (var (r, rs, s) in rows)
        {
            var wrong = rs.Count(x => x.Attempt.Answered && !x.Passed);
            var name = $"{r.Model} [{r.Label}]";
            sb.AppendLine($"  {Trunc(name, 38),-38} {s.Attempts,8} {s.Passed,7}  {Pct(s.PassRate),4} ({Pct(s.PassLow)} to {Pct(s.PassHigh)}){"",3} {s.Answered,8} {wrong,20} {s.Attempts - s.Answered,12}");
        }

        sb.AppendLine();
        sb.AppendLine("  model                                   tools  args  facts  route  cited   p50     p95   tokens in");
        foreach (var (r, _, s) in rows)
            sb.AppendLine($"  {Trunc(r.Model, 38),-38} {Pct(s.ToolsRate),6} {Pct(s.ArgsRate),5} {Pct(s.FactsRate),6} {Pct(s.RouteRate),6} {Pct(s.CitationRate),6} {s.LatencyP50Ms / 1000,5:0.0}s {s.LatencyP95Ms / 1000,6:0.0}s {s.MeanInputTokens,10:0}");

        sb.AppendLine();
        sb.AppendLine("  errors (tool failure / incomplete / provider / other):");
        foreach (var (r, _, s) in rows)
            sb.AppendLine($"    {Trunc(r.Model, 36),-36} {s.ToolFailures} / {s.Incomplete} / {s.ProviderErrors} / {s.OtherErrors}");

        // Questions where the models do not all behave the same.
        var differing = new List<string>();
        foreach (var id in common.Order())
        {
            var cells = rows.Select(x => x.Results.Where(a => a.QuestionId == id).ToList()).ToList();
            var verdicts = cells.Select(c => $"{c.Count(a => a.Passed)}/{c.Count}").ToList();
            if (verdicts.Distinct().Count() > 1)
                differing.Add($"    {id,-4} " + string.Join("  ", rows.Select((x, i) => $"{Trunc(x.Report.Model, 22)}: {verdicts[i]}")));
        }
        sb.AppendLine();
        sb.AppendLine(differing.Count == 0 ? "  No question separates the models." : $"  Questions where results differ ({differing.Count}), passed/attempts:");
        foreach (var d in differing) sb.AppendLine(d);

        // The failure reasons for each model, so a "0%" can be told from "does not support tools".
        sb.AppendLine();
        sb.AppendLine("  Most common failure reason per model:");
        foreach (var (r, rs, _) in rows)
        {
            var top = rs.Where(x => !x.Passed).SelectMany(x => x.Checks.Problems).GroupBy(p => Shorten(p)).OrderByDescending(g => g.Count()).FirstOrDefault();
            sb.AppendLine($"    {Trunc(r.Model, 36),-36} {(top is null ? "(none)" : $"{top.Key} (x{top.Count()})")}");
        }

        sb.AppendLine();
        sb.AppendLine("  Read with care: runs on a free tier hit outages and rate limits at different moments, so 'unavailable' can differ for reasons");
        sb.AppendLine("  that have nothing to do with the model. A small common set cannot separate models that both do well.");
        return sb.ToString();
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "~";

    // Problems embed ids and values; keep the first words so similar failures group together.
    private static string Shorten(string problem)
    {
        var p = problem.Length > 90 ? problem[..90] : problem;
        var colon = p.IndexOf(':');
        return p.StartsWith("no answer", StringComparison.Ordinal) && colon > 0 ? p[..Math.Min(p.Length, colon + 40)] : p;
    }
}
