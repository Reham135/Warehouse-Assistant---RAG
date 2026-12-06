namespace WarehouseAssistant.Eval;

public sealed record Percentiles(double P50, double P95, double Max);

public sealed record ThresholdRow(double Threshold, double AnswerableKept, double UnanswerableDeclined)
{
    /// <summary>Average of the two rates; a threshold that declines everything scores 0.5, not 1.</summary>
    public double Balanced => (AnswerableKept + UnanswerableDeclined) / 2;
}

/// <param name="LowestAnswerableTop1">The weakest top-1 score among questions the corpus CAN answer. A threshold above this declines a real question.</param>
/// <param name="HighestUnanswerableTop1">The strongest top-1 score among questions it cannot. A threshold below this lets a bad question through.</param>
public sealed record ThresholdAnalysis(
    IReadOnlyList<ThresholdRow> Rows,
    ThresholdRow Best,
    double LowestAnswerableTop1,
    double HighestUnanswerableTop1)
{
    /// <summary>If true, a clean threshold exists on this set; if false, the score ranges overlap and no cut-off alone will do.</summary>
    public bool Separable => HighestUnanswerableTop1 < LowestAnswerableTop1;
}

public static class Metrics
{
    /// <summary>Nearest-rank percentile. Fine for tens of samples; do not over-read p95 on 30 questions.</summary>
    public static Percentiles Summarise(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return new Percentiles(0, 0, 0);
        double At(double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
        return new Percentiles(At(0.50), At(0.95), sorted[^1]);
    }

    /// <summary>
    /// For each candidate cut-off on the top-1 similarity score: what share of answerable questions would still be
    /// answered, and what share of unanswerable ones would be declined. Candidates are midpoints between observed scores.
    /// </summary>
    public static ThresholdAnalysis? AnalyseThresholds(IReadOnlyList<(bool Answerable, double Top1)> items)
    {
        var answerable = items.Where(i => i.Answerable).Select(i => i.Top1).ToList();
        var unanswerable = items.Where(i => !i.Answerable).Select(i => i.Top1).ToList();
        if (answerable.Count == 0 || unanswerable.Count == 0) return null;

        var scores = items.Select(i => i.Top1).Distinct().OrderBy(s => s).ToList();
        var candidates = new List<double> { scores[0] - 0.001 };
        for (var i = 0; i + 1 < scores.Count; i++) candidates.Add((scores[i] + scores[i + 1]) / 2);
        candidates.Add(scores[^1] + 0.001);

        var rows = candidates
            .Select(t => new ThresholdRow(t,
                answerable.Count(s => s >= t) / (double)answerable.Count,
                unanswerable.Count(s => s < t) / (double)unanswerable.Count))
            .ToList();

        // Highest balanced score; among ties prefer the lower threshold (declining less is the safer default).
        var best = rows.OrderByDescending(r => r.Balanced).ThenBy(r => r.Threshold).First();
        return new ThresholdAnalysis(rows, best, answerable.Min(), unanswerable.Max());
    }
}
