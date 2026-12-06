using System.Text;
using System.Text.Json;

namespace WarehouseAssistant.Eval;

public sealed record EvalConfig(
    string Label,
    int ChunkSizeTokens,
    int OverlapPercent,
    bool MergeSmallSections,
    int TopK,
    double MinScore,
    string EmbeddingModel,
    int EmbeddingDimensions,
    string DocumentPrefix,
    string QueryPrefix,
    string? ChatModel,
    int? ChunksInCorpus,
    string Store = "qdrant");

public sealed record RetrievalMetrics(
    int Answerable,
    IReadOnlyDictionary<int, double> HitAtK,
    IReadOnlyDictionary<int, double> RecallAtK,
    double Mrr,
    IReadOnlyDictionary<string, double> HitAtTopKByType,
    IReadOnlyDictionary<string, int> CountByType);

public sealed record DeclineMetrics(
    int Unanswerable,
    double UnanswerableDeclinedAtMinScore,
    double AnswerableDeclinedAtMinScore,
    ThresholdAnalysis? Threshold);

public sealed record LatencyMetrics(Percentiles Embed, Percentiles Search, Percentiles Retrieval);

public sealed record AnswerRow(
    bool Declined,
    string? DeclineReason,
    string Answer,
    IReadOnlyList<int> CitationNumbers,
    bool HasValidCitation,
    bool? FactsFound,
    bool? CitesEvidence,
    long? InputTokens,
    long? OutputTokens,
    long TotalMs,
    string? Error);

/// <summary>
/// Rates are null when there were no samples for them (for example every unanswerable question failed with a provider
/// error). Null renders as "n/a"; a 0% there would read as a finding when it is only an absence of data.
/// </summary>
public sealed record AnswerMetrics(
    int Asked,
    int Errors,
    double? UnanswerableDeclinedRate,
    double? AnswerableAnsweredRate,
    double? FactRecallRate,
    double? CitesEvidenceRate,
    double? ValidCitationRate,
    double AvgInputTokens,
    double AvgOutputTokens,
    Percentiles TotalMs,
    int AnswerableSamples = 0,
    int UnanswerableSamples = 0);

public sealed record QuestionResult(
    string Id,
    string Type,
    string Question,
    bool Answerable,
    IReadOnlyList<int> RequirementRanks,
    double ReciprocalRank,
    float Top1Score,
    IReadOnlyList<RankedHit> Top,
    AnswerRow? Answer);

public sealed record EvalReport(
    DateTimeOffset Timestamp,
    EvalConfig Config,
    RetrievalMetrics Retrieval,
    DeclineMetrics Decline,
    LatencyMetrics Latency,
    AnswerMetrics? Answers,
    IReadOnlyList<QuestionResult> Questions)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"{Timestamp:yyyyMMdd-HHmmss}-{Sanitise(Config.Label)}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(this, Json));
        return file;
    }

    public static EvalReport Load(string path) =>
        JsonSerializer.Deserialize<EvalReport>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"Not an eval report: {path}");

    private static string Sanitise(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
}

public static class ReportRenderer
{
    private static string Pct(double v) => $"{v * 100,5:F1}%";

    /// <summary>A rate with its sample size, or "n/a" when there were no samples: never a misleading 0%.</summary>
    private static string PctN(double? v, int? samples = null) =>
        v is null ? "  n/a (no samples)" : samples is { } n ? $"{Pct(v.Value)} (of {n})" : Pct(v.Value);

    public static string Render(EvalReport r, int missesToShow = 12)
    {
        var sb = new StringBuilder();
        var c = r.Config;
        var topK = c.TopK;

        sb.AppendLine($"=== Evaluation: {c.Label} ({r.Timestamp:u}) ===");
        sb.AppendLine($"chunk={c.ChunkSizeTokens} tok  overlap={c.OverlapPercent}%  merge={c.MergeSmallSections}  k={topK}  minScore={c.MinScore:F3}" +
                      $"  chunks={(c.ChunksInCorpus?.ToString() ?? "n/a")}  store={c.Store}");
        sb.AppendLine($"embedding={c.EmbeddingModel} ({c.EmbeddingDimensions}d)  docPrefix='{c.DocumentPrefix}' queryPrefix='{c.QueryPrefix}'" +
                      (c.ChatModel is null ? "" : $"  chat={c.ChatModel}"));
        sb.AppendLine();

        var m = r.Retrieval;
        sb.AppendLine($"RETRIEVAL  ({m.Answerable} answerable questions)");
        sb.AppendLine($"  headline: Hit@{topK} = {Pct(m.HitAtK.GetValueOrDefault(topK))}   (every required passage found in the top {topK})");
        sb.AppendLine("  k      " + string.Join("  ", m.HitAtK.Keys.OrderBy(k => k).Select(k => $"{k,6}")));
        sb.AppendLine("  Hit@k  " + string.Join("  ", m.HitAtK.OrderBy(kv => kv.Key).Select(kv => Pct(kv.Value))));
        sb.AppendLine("  Recall " + string.Join("  ", m.RecallAtK.OrderBy(kv => kv.Key).Select(kv => Pct(kv.Value))) + "   (share of required passages found, partial credit)");
        sb.AppendLine($"  MRR    {m.Mrr:F3}");
        sb.AppendLine($"  Hit@{topK} by type: " + string.Join(", ", m.HitAtTopKByType.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {Pct(kv.Value).Trim()} (n={m.CountByType[kv.Key]})")));
        sb.AppendLine();

        var d = r.Decline;
        sb.AppendLine($"DECLINING  ({d.Unanswerable} unanswerable questions)");
        sb.AppendLine($"  at MinScore={c.MinScore:F3}: {Pct(d.UnanswerableDeclinedAtMinScore).Trim()} of unanswerable declined before the model; {Pct(d.AnswerableDeclinedAtMinScore).Trim()} of answerable wrongly declined");
        if (d.Threshold is { } t)
        {
            sb.AppendLine($"  top-1 score range: answerable >= {t.LowestAnswerableTop1:F3}, unanswerable <= {t.HighestUnanswerableTop1:F3}  -> " +
                          (t.Separable ? "separable by a threshold" : "OVERLAP: no single cut-off separates them"));
            sb.AppendLine("    threshold   answered(ok)  declined(ok)  balanced");
            foreach (var row in Sample(t.Rows, 10, t.Best))
                sb.AppendLine($"    {row.Threshold,9:F3}   {Pct(row.AnswerableKept)}        {Pct(row.UnanswerableDeclined)}       {Pct(row.Balanced)}{(row == t.Best ? "   <- best on this set" : "")}");
            sb.AppendLine("    CAUTION: tuned and measured on the same few questions. Treat the best threshold as a starting point, not a result.");
        }
        sb.AppendLine();

        var l = r.Latency;
        sb.AppendLine("LATENCY (ms)        p50     p95     max");
        sb.AppendLine($"  embed question {l.Embed.P50,7:F0} {l.Embed.P95,7:F0} {l.Embed.Max,7:F0}");
        sb.AppendLine($"  vector search  {l.Search.P50,7:F0} {l.Search.P95,7:F0} {l.Search.Max,7:F0}");
        sb.AppendLine($"  retrieval      {l.Retrieval.P50,7:F0} {l.Retrieval.P95,7:F0} {l.Retrieval.Max,7:F0}");

        if (r.Answers is { } a)
        {
            sb.AppendLine();
            sb.AppendLine($"ANSWERS  ({a.Asked} answered, {a.Errors} failed)");
            if (a.Errors > 0)
            {
                sb.AppendLine($"  *** WARNING: {a.Errors} of {a.Asked + a.Errors} questions FAILED (provider errors). Every rate below covers only the {a.Asked} that");
                sb.AppendLine("  *** were answered; failed questions are NOT counted as wrong answers or as declines. Do not quote these as the full set.");
            }
            sb.AppendLine($"  unanswerable declined          {PctN(a.UnanswerableDeclinedRate, a.UnanswerableSamples)}");
            sb.AppendLine($"  answerable actually answered   {PctN(a.AnswerableAnsweredRate, a.AnswerableSamples)}");
            sb.AppendLine($"  expected facts present         {PctN(a.FactRecallRate)}   (substring check: indicative, not a grade)");
            sb.AppendLine($"  cites a passage with evidence  {PctN(a.CitesEvidenceRate)}");
            sb.AppendLine($"  answers with a valid citation  {PctN(a.ValidCitationRate)}");
            sb.AppendLine($"  tokens/question                in {a.AvgInputTokens:F0}  out {a.AvgOutputTokens:F0}");
            sb.AppendLine($"  end-to-end latency (ms)        p50 {a.TotalMs.P50:F0}  p95 {a.TotalMs.P95:F0}  max {a.TotalMs.Max:F0}");
        }

        var misses = r.Questions.Where(q => q.Answerable && q.RequirementRanks.Any(rank => rank == 0 || rank > topK)).ToList();
        if (misses.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"MISSES at k={topK} ({misses.Count}):");
            foreach (var q in misses.Take(missesToShow))
            {
                sb.AppendLine($"  {q.Id} [{q.Type}] {q.Question}");
                sb.AppendLine($"      required-passage ranks: [{string.Join(", ", q.RequirementRanks.Select(x => x == 0 ? "-" : x.ToString()))}]  (- = not in retrieved results)");
                foreach (var h in q.Top.Take(3))
                    sb.AppendLine($"      {(h.ContainsEvidence ? "*" : " ")} {h.Score:F3}  {h.Document} > {h.Section}");
            }
            if (misses.Count > missesToShow) sb.AppendLine($"  ... and {misses.Count - missesToShow} more (see the JSON report)");
        }
        return sb.ToString();
    }

    public static string RenderComparison(EvalReport before, EvalReport after)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== Comparison: '{before.Config.Label}'  ->  '{after.Config.Label}' ===");

        var diffs = ConfigDiff(before.Config, after.Config).ToList();
        sb.AppendLine(diffs.Count == 0 ? "config: identical" : "config changed: " + string.Join("; ", diffs));
        sb.AppendLine();
        sb.AppendLine($"{"metric",-28}{"before",10}{"after",10}{"delta",10}");

        void Row(string name, double b, double a, bool percent = true, bool lowerIsBetter = false)
        {
            var delta = a - b;
            var mark = Math.Abs(delta) < 1e-9 ? "" : (delta > 0) ^ lowerIsBetter ? "  better" : "  worse";
            string F(double v) => percent ? $"{v * 100:F1}%" : $"{v:F1}";
            sb.AppendLine($"{name,-28}{F(b),10}{F(a),10}{(percent ? $"{delta * 100:+0.0;-0.0;0.0}pp" : $"{delta:+0.0;-0.0;0.0}"),10}{mark}");
        }

        foreach (var k in before.Retrieval.HitAtK.Keys.Intersect(after.Retrieval.HitAtK.Keys).OrderBy(k => k))
            Row($"Hit@{k}", before.Retrieval.HitAtK[k], after.Retrieval.HitAtK[k]);
        foreach (var k in before.Retrieval.RecallAtK.Keys.Intersect(after.Retrieval.RecallAtK.Keys).OrderBy(k => k))
            Row($"Recall@{k}", before.Retrieval.RecallAtK[k], after.Retrieval.RecallAtK[k]);
        Row("MRR", before.Retrieval.Mrr, after.Retrieval.Mrr, percent: false);
        foreach (var type in before.Retrieval.HitAtTopKByType.Keys.Intersect(after.Retrieval.HitAtTopKByType.Keys).OrderBy(t => t))
            Row($"Hit@k {type}", before.Retrieval.HitAtTopKByType[type], after.Retrieval.HitAtTopKByType[type]);
        Row("retrieval p50 (ms)", before.Latency.Retrieval.P50, after.Latency.Retrieval.P50, percent: false, lowerIsBetter: true);
        Row("retrieval p95 (ms)", before.Latency.Retrieval.P95, after.Latency.Retrieval.P95, percent: false, lowerIsBetter: true);

        // Which individual questions changed: the real story behind an aggregate move.
        var topK = after.Config.TopK;
        bool Hit(QuestionResult q, int k) => q.Answerable && q.RequirementRanks.All(r => r > 0 && r <= k);
        var beforeById = before.Questions.ToDictionary(q => q.Id);
        var gained = after.Questions.Where(q => beforeById.TryGetValue(q.Id, out var b) && !Hit(b, before.Config.TopK) && Hit(q, topK)).Select(q => q.Id).ToList();
        var lost = after.Questions.Where(q => beforeById.TryGetValue(q.Id, out var b) && Hit(b, before.Config.TopK) && !Hit(q, topK)).Select(q => q.Id).ToList();
        sb.AppendLine();
        sb.AppendLine($"questions newly hit: {(gained.Count == 0 ? "none" : string.Join(", ", gained))}");
        sb.AppendLine($"questions newly missed: {(lost.Count == 0 ? "none" : string.Join(", ", lost))}");
        return sb.ToString();
    }

    public static string RenderSweepSummary(IReadOnlyList<EvalReport> reports)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Sweep summary (best Hit@k first) ===");
        sb.AppendLine($"{"config",-34}{"chunks",7}{"Hit@1",8}{"Hit@3",8}{"Hit@5",8}{"Recall@5",10}{"MRR",7}{"p50 ms",8}");
        foreach (var r in reports.OrderByDescending(r => r.Retrieval.HitAtK.GetValueOrDefault(r.Config.TopK)).ThenByDescending(r => r.Retrieval.Mrr))
        {
            var h = r.Retrieval.HitAtK;
            sb.AppendLine($"{r.Config.Label,-34}{r.Config.ChunksInCorpus?.ToString() ?? "-",7}{Pct(h.GetValueOrDefault(1)),8}{Pct(h.GetValueOrDefault(3)),8}{Pct(h.GetValueOrDefault(5)),8}" +
                          $"{Pct(r.Retrieval.RecallAtK.GetValueOrDefault(5)),10}{r.Retrieval.Mrr,7:F3}{r.Latency.Retrieval.P50,8:F0}");
        }
        sb.AppendLine("Note: differences of one question are ~3 points on a set this size; do not over-read small gaps.");
        return sb.ToString();
    }

    private static IEnumerable<string> ConfigDiff(EvalConfig a, EvalConfig b)
    {
        if (a.ChunkSizeTokens != b.ChunkSizeTokens) yield return $"chunk {a.ChunkSizeTokens}->{b.ChunkSizeTokens}";
        if (a.OverlapPercent != b.OverlapPercent) yield return $"overlap {a.OverlapPercent}->{b.OverlapPercent}%";
        if (a.MergeSmallSections != b.MergeSmallSections) yield return $"merge {a.MergeSmallSections}->{b.MergeSmallSections}";
        if (a.TopK != b.TopK) yield return $"k {a.TopK}->{b.TopK}";
        if (a.Store != b.Store) yield return $"store {a.Store}->{b.Store}";
        if (Math.Abs(a.MinScore - b.MinScore) > 1e-9) yield return $"minScore {a.MinScore}->{b.MinScore}";
        if (a.EmbeddingModel != b.EmbeddingModel) yield return $"embedding {a.EmbeddingModel}->{b.EmbeddingModel}";
        if (a.DocumentPrefix != b.DocumentPrefix || a.QueryPrefix != b.QueryPrefix) yield return "task prefixes";
    }

    /// <summary>At most n rows, evenly spread, always including the best.</summary>
    private static IEnumerable<ThresholdRow> Sample(IReadOnlyList<ThresholdRow> rows, int n, ThresholdRow best)
    {
        if (rows.Count <= n) return rows;
        var picked = Enumerable.Range(0, n).Select(i => rows[(int)Math.Round(i * (rows.Count - 1) / (double)(n - 1))]).ToList();
        if (!picked.Contains(best)) picked.Add(best);
        return picked.Distinct().OrderBy(r => r.Threshold);
    }
}
