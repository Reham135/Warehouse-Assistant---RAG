using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Eval;

public sealed record RankedHit(string Document, string Section, float Score, bool ContainsEvidence);

/// <param name="RequirementRanks">For each expected requirement, the 1-based rank of the first retrieved chunk that
/// satisfies it, or 0 if none of the retrieved chunks does.</param>
/// <param name="Top">The best few hits, for the miss report.</param>
public sealed record QuestionRetrieval(IReadOnlyList<int> RequirementRanks, IReadOnlyList<RankedHit> Top, float Top1Score);

public static class Scoring
{
    public static bool Matches(EvidenceRef evidence, Chunk chunk) =>
        string.Equals(chunk.DocumentPath, evidence.Document, StringComparison.Ordinal)
        && TextNorm.Normalize(chunk.Text).Contains(TextNorm.Normalize(evidence.Evidence));

    public static bool Satisfies(Requirement requirement, Chunk chunk) =>
        requirement.Alternatives().Any(a => Matches(a, chunk));

    /// <param name="ranked">Retrieved chunks, best first.</param>
    public static QuestionRetrieval Score(EvalQuestion question, IReadOnlyList<RetrievedChunk> ranked, int topShown = 5)
    {
        var ranks = question.Requirements
            .Select(req =>
            {
                for (var i = 0; i < ranked.Count; i++)
                    if (Satisfies(req, ranked[i].Chunk)) return i + 1;
                return 0;
            })
            .ToList();

        var top = ranked.Take(topShown)
            .Select(h => new RankedHit(h.Chunk.DocumentPath, h.Chunk.HeadingPath, h.Score,
                question.Requirements.Any(r => Satisfies(r, h.Chunk))))
            .ToList();

        return new QuestionRetrieval(ranks, top, ranked.Count > 0 ? ranked[0].Score : 0f);
    }

    /// <summary>Requirements found within the first k results.</summary>
    public static int FoundAt(IReadOnlyList<int> ranks, int k) => ranks.Count(r => r > 0 && r <= k);

    /// <summary>1/rank of the first requirement found, 0 if none. Rewards getting *something* right near the top.</summary>
    public static double ReciprocalRank(IReadOnlyList<int> ranks)
    {
        var found = ranks.Where(r => r > 0).ToList();
        return found.Count == 0 ? 0 : 1.0 / found.Min();
    }
}
