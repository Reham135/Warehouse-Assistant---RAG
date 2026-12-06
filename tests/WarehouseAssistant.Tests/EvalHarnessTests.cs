using Microsoft.Extensions.Logging.Abstractions;
using WarehouseAssistant.Application.Chunking;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Domain;
using WarehouseAssistant.Eval;
using Opts = Microsoft.Extensions.Options.Options;

namespace WarehouseAssistant.Tests;

public class EvalSetTests
{
    private static readonly string Docs = RepoRoot.Find("data", "documents");
    private static readonly string QuestionsFile = RepoRoot.Find("data", "eval", "questions.json");

    [Fact]
    public void The_shipped_question_set_is_valid_against_the_shipped_documents()
    {
        var set = EvalSet.Load(QuestionsFile);
        Assert.Empty(set.Validate(Docs));
    }

    [Fact]
    public void The_shipped_set_meets_the_brief_size_and_includes_the_hard_cases()
    {
        var set = EvalSet.Load(QuestionsFile);

        Assert.InRange(set.Questions.Count, 20, 30);
        var byType = set.Questions.GroupBy(q => q.Type).ToDictionary(g => g.Key, g => g.Count());
        Assert.True(byType["paraphrase"] >= 5, "wording that shares no keywords with the source");
        Assert.True(byType["multi-doc"] >= 3, "answers spanning two documents");
        Assert.True(byType["unanswerable"] >= 3, "questions the corpus cannot answer");
        // "Spans two documents" must actually mean two different documents.
        Assert.All(set.Questions.Where(q => q.Type == "multi-doc"),
            q => Assert.True(q.Requirements.Select(r => r.Document).Distinct().Count() >= 2, q.Id));
    }

    private static string Validate(string json, out IReadOnlyList<string> problems)
    {
        var dir = Directory.CreateTempSubdirectory("evalset").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "doc.md"), "# Title\n\n## Real section\n\nThe seal must **match** the bill of lading.\n");
            var file = Path.Combine(dir, "q.json");
            File.WriteAllText(file, json);
            problems = EvalSet.Load(file).Validate(dir);
            return string.Join("\n", problems);
        }
        finally { Directory.Delete(dir, true); }
    }

    private const string Good = """{ "id":"A1","type":"direct","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match the bill"}] }""";

    [Fact]
    public void A_well_formed_question_passes_even_when_the_document_uses_markdown_emphasis()
    {
        Validate($$"""{ "version":1, "questions":[ {{Good}} ] }""", out var problems);
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("""{"id":"A1","type":"direct","question":"q?","expected":[{"document":"missing.md","section":"Real section","evidence":"seal"}]}""", "document not found")]
    [InlineData("""{"id":"A1","type":"direct","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"a typo here"}]}""", "evidence not found")]
    [InlineData("""{"id":"A1","type":"direct","question":"q?","expected":[{"document":"doc.md","section":"No such heading","evidence":"seal must match"}]}""", "not a heading")]
    [InlineData("""{"id":"A1","type":"weird","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match"}]}""", "unknown type")]
    [InlineData("""{"id":"A1","type":"unanswerable","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match"}]}""", "unanswerable question has expected")]
    [InlineData("""{"id":"A1","type":"direct","question":"q?"}""", "no expected evidence")]
    [InlineData("""{"id":"A1","type":"multi-doc","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match"}]}""", "at least two")]
    [InlineData("""{"id":"A1","type":"direct","question":"","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match"}]}""", "empty question")]
    public void The_validator_catches_broken_labels(string question, string expectedProblem)
    {
        Validate($$"""{ "version":1, "questions":[ {{question}} ] }""", out var problems);
        Assert.Contains(problems, p => p.Contains(expectedProblem, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Duplicate_ids_are_reported()
    {
        Validate($$"""{ "version":1, "questions":[ {{Good}}, {{Good}} ] }""", out var problems);
        Assert.Contains(problems, p => p.Contains("Duplicate question id"));
    }

    [Fact]
    public void Alternatives_are_validated_too()
    {
        var q = """{"id":"A1","type":"direct","question":"q?","expected":[{"document":"doc.md","section":"Real section","evidence":"seal must match","alsoAccept":[{"document":"doc.md","section":"Real section","evidence":"not in the document"}]}]}""";
        Validate($$"""{ "version":1, "questions":[ {{q}} ] }""", out var problems);
        Assert.Contains(problems, p => p.Contains("evidence not found"));
    }

    /// <summary>
    /// If a chunking setting split an evidence phrase across two chunks, that question could never be hit and would
    /// be reported as a retrieval failure. This keeps the labels valid across the whole planned sweep.
    /// </summary>
    [Theory]
    [InlineData(200, 15, false)]
    [InlineData(200, 0, false)]
    [InlineData(400, 15, false)]
    [InlineData(800, 15, false)]
    [InlineData(200, 15, true)]
    [InlineData(400, 15, true)]
    [InlineData(800, 15, true)]
    [InlineData(800, 0, true)]
    public void Every_required_passage_is_reachable_in_some_chunk_for_every_swept_configuration(int size, int overlap, bool merge)
    {
        var chunks = Directory.GetFiles(Docs, "*.md").SelectMany(f =>
            MarkdownChunker.Chunk(Path.GetFileName(f), File.ReadAllText(f), size, overlap, merge)).ToList();

        var unreachable = EvalSet.Load(QuestionsFile).Questions
            .SelectMany(q => q.Requirements.Select(r => (q.Id, Req: r)))
            .Where(x => !chunks.Any(c => Scoring.Satisfies(x.Req, c)))
            .Select(x => $"{x.Id}: \"{x.Req.Evidence}\"")
            .ToList();

        Assert.True(unreachable.Count == 0,
            $"chunk={size} overlap={overlap} merge={merge}: phrases split across chunks -> {string.Join("; ", unreachable)}");
    }
}

public class ScoringTests
{
    private static Chunk C(string doc, string text) => new(Guid.NewGuid(), doc, 0, "H", text, "h");
    private static RetrievedChunk R(string doc, string text, float score = 0.5f) => new(C(doc, text), score);
    private static EvalQuestion Q(params Requirement[] reqs) => new("Q", reqs.Length > 1 ? "multi-doc" : "direct", "q?", reqs);
    private static Requirement Req(string doc, string evidence, params EvidenceRef[] also) =>
        new(doc, "S", evidence, also.Length == 0 ? null : also);

    [Fact]
    public void Rank_is_the_one_based_position_of_the_first_matching_chunk()
    {
        var s = Scoring.Score(Q(Req("a.md", "30 days")),
            [R("b.md", "unrelated"), R("a.md", "other"), R("a.md", "within 30 days of delivery")]);
        Assert.Equal([3], s.RequirementRanks);
    }

    [Fact]
    public void Not_found_is_rank_zero()
    {
        var s = Scoring.Score(Q(Req("a.md", "30 days")), [R("a.md", "nothing relevant")]);
        Assert.Equal([0], s.RequirementRanks);
        Assert.Equal(0, Scoring.ReciprocalRank(s.RequirementRanks));
    }

    [Fact]
    public void The_right_phrase_in_the_wrong_document_does_not_count()
    {
        var s = Scoring.Score(Q(Req("a.md", "30 days")), [R("other.md", "within 30 days")]);
        Assert.Equal([0], s.RequirementRanks);
    }

    [Fact]
    public void Matching_ignores_case_whitespace_and_markdown_emphasis()
    {
        var s = Scoring.Score(Q(Req("a.md", "within 30 days of the delivery date")), [R("a.md", "Within   **30 days**\nof the Delivery Date recorded")]);
        Assert.Equal([1], s.RequirementRanks);
    }

    [Fact]
    public void An_alternative_location_satisfies_the_requirement()
    {
        var req = Req("a.md", "14:00 here", new EvidenceRef("b.md", "S", "also 14:00 there"));
        var s = Scoring.Score(Q(req), [R("x.md", "no"), R("b.md", "it is also 14:00 there")]);
        Assert.Equal([2], s.RequirementRanks);
    }

    [Fact]
    public void Multi_requirement_questions_get_one_rank_per_requirement()
    {
        var s = Scoring.Score(Q(Req("a.md", "alpha"), Req("b.md", "beta")),
            [R("b.md", "beta fact"), R("c.md", "x"), R("d.md", "y")]);
        Assert.Equal([0, 1], s.RequirementRanks);
        Assert.Equal(1, Scoring.FoundAt(s.RequirementRanks, 5));
        Assert.Equal(1.0, Scoring.ReciprocalRank(s.RequirementRanks));
    }

    [Fact]
    public void FoundAt_respects_k()
    {
        IReadOnlyList<int> ranks = [1, 4, 0];
        Assert.Equal(1, Scoring.FoundAt(ranks, 1));
        Assert.Equal(1, Scoring.FoundAt(ranks, 3));
        Assert.Equal(2, Scoring.FoundAt(ranks, 4));
    }

    [Fact]
    public void Reciprocal_rank_uses_the_best_found_requirement()
    {
        Assert.Equal(0.5, Scoring.ReciprocalRank([4, 2, 0]));
    }

    [Fact]
    public void Top_hits_are_flagged_when_they_contain_evidence_and_keep_scores()
    {
        var s = Scoring.Score(Q(Req("a.md", "answer")), [R("x.md", "no", 0.9f), R("a.md", "the answer", 0.8f)]);
        Assert.False(s.Top[0].ContainsEvidence);
        Assert.True(s.Top[1].ContainsEvidence);
        Assert.Equal(0.9f, s.Top1Score);
    }

    [Fact]
    public void Empty_results_score_as_missed_with_zero_top_score()
    {
        var s = Scoring.Score(Q(Req("a.md", "x")), []);
        Assert.Equal([0], s.RequirementRanks);
        Assert.Equal(0f, s.Top1Score);
    }
}

public class MetricsTests
{
    [Fact]
    public void Percentiles_use_nearest_rank()
    {
        var p = Metrics.Summarise(Enumerable.Range(1, 100).Select(i => (double)i));
        Assert.Equal(50, p.P50);
        Assert.Equal(95, p.P95);
        Assert.Equal(100, p.Max);
    }

    [Fact]
    public void Percentiles_of_nothing_are_zero() => Assert.Equal(new Percentiles(0, 0, 0), Metrics.Summarise([]));

    [Fact]
    public void Percentiles_of_one_value_are_that_value() => Assert.Equal(new Percentiles(7, 7, 7), Metrics.Summarise([7]));

    [Fact]
    public void Separable_scores_yield_a_perfect_threshold_between_the_groups()
    {
        var a = Metrics.AnalyseThresholds([(true, 0.8), (true, 0.7), (true, 0.6), (false, 0.3), (false, 0.2)])!;

        Assert.True(a.Separable);
        Assert.Equal(1.0, a.Best.Balanced);
        Assert.InRange(a.Best.Threshold, 0.3, 0.6);
        Assert.Equal(0.6, a.LowestAnswerableTop1);
        Assert.Equal(0.3, a.HighestUnanswerableTop1);
    }

    [Fact]
    public void Overlapping_scores_are_reported_as_not_separable_and_the_best_is_imperfect()
    {
        var a = Metrics.AnalyseThresholds([(true, 0.8), (true, 0.4), (false, 0.5), (false, 0.2)])!;

        Assert.False(a.Separable);
        Assert.True(a.Best.Balanced < 1.0);
    }

    [Fact]
    public void Ties_prefer_the_lower_threshold_so_we_decline_less()
    {
        var a = Metrics.AnalyseThresholds([(true, 0.9), (false, 0.1)])!;
        var perfect = a.Rows.Where(r => r.Balanced == 1.0).Min(r => r.Threshold);
        Assert.Equal(perfect, a.Best.Threshold);
    }

    [Fact]
    public void Extreme_thresholds_behave_as_expected()
    {
        var a = Metrics.AnalyseThresholds([(true, 0.8), (false, 0.2)])!;
        var lowest = a.Rows.First();
        var highest = a.Rows.Last();
        Assert.Equal(1.0, lowest.AnswerableKept);       // declines nothing
        Assert.Equal(0.0, lowest.UnanswerableDeclined);
        Assert.Equal(0.0, highest.AnswerableKept);      // declines everything
        Assert.Equal(1.0, highest.UnanswerableDeclined);
        Assert.Equal(0.5, highest.Balanced);            // declining everything is not "good"
    }

    [Fact]
    public void Threshold_analysis_needs_both_kinds_of_question()
    {
        Assert.Null(Metrics.AnalyseThresholds([(true, 0.5), (true, 0.6)]));
        Assert.Null(Metrics.AnalyseThresholds([(false, 0.5)]));
        Assert.Null(Metrics.AnalyseThresholds([]));
    }
}

public class RunOptionsTests
{
    [Fact]
    public void Parses_overrides_and_flags()
    {
        var o = RunOptions.Parse(["--chunk-size", "200", "--overlap", "10", "--merge", "true", "--top-k", "3", "--min-score", "0.42", "--answers", "--delay-ms", "500", "--no-ingest", "--label", "x"]);

        Assert.Equal(new Overrides(200, 10, true, 3, 0.42), o.Overrides);
        Assert.True(o.Answers);
        Assert.True(o.NoIngest);
        Assert.Equal(500, o.DelayMs);
        Assert.Equal("x", o.Label);
    }

    [Fact]
    public void Sweep_expands_to_the_cartesian_product()
    {
        var o = RunOptions.Parse(["--sweep", "chunk=200,400,800", "merge=false,true", "--top-k", "5"]);
        var combos = o.ExpandSweep().ToList();

        Assert.Equal(6, combos.Count);
        Assert.All(combos, c => Assert.Equal(5, c.TopK));
        Assert.Equal(3, combos.Select(c => c.ChunkSize).Distinct().Count());
        Assert.Equal(2, combos.Select(c => c.Merge).Distinct().Count());
        Assert.Equal(6, combos.Select(c => (c.ChunkSize, c.Merge)).Distinct().Count());
    }

    [Fact]
    public void Without_a_sweep_there_is_exactly_one_run() =>
        Assert.Single(RunOptions.Parse(["--chunk-size", "300"]).ExpandSweep());

    [Fact]
    public void Compare_takes_two_files()
    {
        var o = RunOptions.Parse(["--compare", "a.json", "b.json"]);
        Assert.Equal(("a.json", "b.json"), o.Compare);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--chunk-size")]
    [InlineData("--sweep")]
    [InlineData("--sweep", "nokey")]
    [InlineData("--sweep", "colour=red")]
    public void Bad_arguments_are_rejected(params string[] args) =>
        Assert.ThrowsAny<ArgumentException>(() => RunOptions.Parse(args));
}

public class EvalAggregationTests
{
    private static QuestionResult Answerable(string id, string type, int[] ranks, float top1 = 0.7f) =>
        new(id, type, "q", true, ranks, Scoring.ReciprocalRank(ranks), top1, [], null);

    private static QuestionResult Unanswerable(string id, float top1) =>
        new(id, "unanswerable", "q", false, [], 0, top1, [], null);

    [Fact]
    public void Hit_requires_every_requirement_and_recall_gives_partial_credit()
    {
        var results = new[]
        {
            Answerable("a", "direct", [1]),            // hit at 1
            Answerable("b", "direct", [4]),            // hit at 5, not at 3
            Answerable("c", "multi-doc", [2, 0]),      // half found
            Answerable("d", "multi-doc", [1, 3]),      // both by 3
        };

        var m = EvalRunner.ComputeRetrieval(results, topK: 5, depth: 10);

        Assert.Equal(4, m.Answerable);
        Assert.Equal(0.25, m.HitAtK[1]);               // only a
        Assert.Equal(0.50, m.HitAtK[3]);               // a, d
        Assert.Equal(0.75, m.HitAtK[5]);               // a, b, d
        Assert.Equal((1 + 1 + 0.5 + 1) / 4.0, m.RecallAtK[5]);
        Assert.Equal((1 + 0.25 + 0.5 + 1) / 4.0, m.Mrr);
        Assert.Equal(1.0, m.HitAtTopKByType["direct"]);
        Assert.Equal(0.5, m.HitAtTopKByType["multi-doc"]);
        Assert.Equal(2, m.CountByType["direct"]);
    }

    [Fact]
    public void Unanswerable_questions_do_not_affect_retrieval_accuracy()
    {
        var m = EvalRunner.ComputeRetrieval([Answerable("a", "direct", [1]), Unanswerable("u", 0.9f)], 5, 10);
        Assert.Equal(1, m.Answerable);
        Assert.Equal(1.0, m.HitAtK[5]);
    }

    [Fact]
    public void The_configured_k_is_always_reported_even_if_unusual()
    {
        var m = EvalRunner.ComputeRetrieval([Answerable("a", "direct", [1])], topK: 7, depth: 10);
        Assert.True(m.HitAtK.ContainsKey(7));
    }

    [Fact]
    public void Decline_rates_follow_the_top_score_against_min_score()
    {
        var results = new[]
        {
            Answerable("a", "direct", [1], top1: 0.8f),
            Answerable("b", "direct", [1], top1: 0.3f),     // wrongly declined at 0.5
            Unanswerable("u1", 0.2f),                       // declined
            Unanswerable("u2", 0.6f),                       // slips through
        };

        var d = EvalRunner.ComputeDecline(results, minScore: 0.5);

        Assert.Equal(2, d.Unanswerable);
        Assert.Equal(0.5, d.UnanswerableDeclinedAtMinScore);
        Assert.Equal(0.5, d.AnswerableDeclinedAtMinScore);
        Assert.NotNull(d.Threshold);
    }

    [Fact]
    public void A_min_score_of_zero_declines_nothing()
    {
        var d = EvalRunner.ComputeDecline([Answerable("a", "direct", [1], 0.8f), Unanswerable("u", 0.1f)], 0.0);
        Assert.Equal(0, d.UnanswerableDeclinedAtMinScore);
        Assert.Equal(0, d.AnswerableDeclinedAtMinScore);
    }
}

public sealed class EvalReportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("evalreport").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static EvalReport Report(string label, int[] ranksQ1, int topK = 5, bool merge = false)
    {
        var results = new List<QuestionResult>
        {
            new("Q1", "direct", "How long?", true, ranksQ1, Scoring.ReciprocalRank(ranksQ1), 0.7f,
                [new RankedHit("a.md", "A > B", 0.7f, true)], null),
            new("Q2", "unanswerable", "Parental leave?", false, [], 0, 0.2f, [new RankedHit("b.md", "C", 0.2f, false)], null),
        };
        return new EvalReport(DateTimeOffset.Parse("2026-11-01T10:00:00Z"),
            new EvalConfig(label, 400, 15, merge, topK, 0.0, "nomic-embed-text", 768, "search_document:", "search_query:", null, 38),
            EvalRunner.ComputeRetrieval(results, topK, 10), EvalRunner.ComputeDecline(results, 0.0),
            new LatencyMetrics(new(10, 20, 25), new(2, 3, 4), new(12, 23, 29)), null, results);
    }

    [Fact]
    public void Reports_survive_a_save_and_load_round_trip()
    {
        var original = Report("run one", [2]);
        var path = original.Save(_dir);
        var loaded = EvalReport.Load(path);

        Assert.Equal(original.Config, loaded.Config);
        Assert.Equal(original.Retrieval.HitAtK, loaded.Retrieval.HitAtK);
        Assert.Equal(original.Questions.Select(q => q.RequirementRanks), loaded.Questions.Select(q => q.RequirementRanks));
        Assert.Contains("run_one", Path.GetFileName(path));   // label is made filesystem-safe
    }

    [Fact]
    public void Rendered_report_states_the_headline_number_and_lists_misses()
    {
        var text = ReportRenderer.Render(Report("miss", [0]));

        Assert.Contains("Hit@5", text);
        Assert.Contains("MISSES at k=5 (1)", text);
        Assert.Contains("Q1", text);
        Assert.Contains("How long?", text);
    }

    [Fact]
    public void A_perfect_run_lists_no_misses()
    {
        Assert.DoesNotContain("MISSES", ReportRenderer.Render(Report("perfect", [1])));
    }

    [Fact]
    public void Comparison_shows_the_config_change_the_metric_delta_and_which_questions_moved()
    {
        var before = Report("before", [0]);
        var after = Report("after", [1], merge: true);

        var text = ReportRenderer.RenderComparison(before, after);

        Assert.Contains("merge False->True", text);
        Assert.Contains("better", text);
        Assert.Contains("questions newly hit: Q1", text);
        Assert.Contains("questions newly missed: none", text);
    }

    [Fact]
    public void Comparison_flags_regressions()
    {
        var text = ReportRenderer.RenderComparison(Report("before", [1]), Report("after", [0]));
        Assert.Contains("worse", text);
        Assert.Contains("questions newly missed: Q1", text);
    }

    [Fact]
    public void Sweep_summary_orders_best_first()
    {
        var text = ReportRenderer.RenderSweepSummary([Report("weak", [0]), Report("strong", [1])]);
        Assert.True(text.IndexOf("strong", StringComparison.Ordinal) < text.IndexOf("weak", StringComparison.Ordinal));
    }
}

/// <summary>
/// The whole harness path (real ingestion, real retrieval service, real scoring) over the real corpus and real question set,
/// with a toy lexical embedder instead of a model. Proves the plumbing works end to end. The number it produces says
/// nothing about how a real embedding model will do, and must never be quoted as the project's accuracy.
/// </summary>
public class HarnessPlumbingTests
{
    [Fact]
    public async Task The_full_harness_path_runs_over_the_real_corpus_and_question_set()
    {
        var store = new FakeVectorStore();
        var embedder = new KeywordEmbedder();
        var docs = RepoRoot.Find("data", "documents");

        await new IngestionService(store, embedder, Opts.Create(new RagOptions { ChunkSizeTokens = 400, MergeSmallSections = true }),
            Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions }),
            Opts.Create(new PathsOptions { DocumentsPath = docs }), NullLogger<IngestionService>.Instance).IngestAsync(default);

        var retrieval = new RetrievalService(store, embedder, Opts.Create(new RagOptions { TopK = 5 }),
            Opts.Create(new EmbeddingOptions { Model = "kw", Dimensions = KeywordEmbedder.Dimensions }));

        var set = EvalSet.Load(RepoRoot.Find("data", "eval", "questions.json"));
        var results = new List<QuestionResult>();
        foreach (var q in set.Questions)
        {
            var r = await retrieval.RetrieveAsync(q.Question, default, topK: 10);
            var s = Scoring.Score(q, r.Hits);
            results.Add(new QuestionResult(q.Id, q.Type, q.Question, q.Answerable, s.RequirementRanks,
                Scoring.ReciprocalRank(s.RequirementRanks), s.Top1Score, s.Top, null));
        }

        var m = EvalRunner.ComputeRetrieval(results, 5, 10);
        Assert.Equal(25, m.Answerable);
        Assert.Equal(set.Questions.Count, results.Count);
        // Plumbing sanity only: a lexical embedder over keyword-rich questions must find a decent share, and k can only help.
        Assert.True(m.HitAtK[10] >= m.HitAtK[5] && m.HitAtK[5] >= m.HitAtK[3] && m.HitAtK[3] >= m.HitAtK[1]);
        Assert.True(m.HitAtK[10] > 0.3, $"Hit@10 was {m.HitAtK[10]:P0}: the harness is not connecting questions to their passages");
        Assert.NotNull(EvalRunner.ComputeDecline(results, 0.0).Threshold);
        Assert.False(string.IsNullOrWhiteSpace(ReportRenderer.RenderSweepSummary([
            new EvalReport(DateTimeOffset.UtcNow, new EvalConfig("x", 400, 15, true, 5, 0, "kw", 4096, "", "", null, 38), m,
                EvalRunner.ComputeDecline(results, 0), new LatencyMetrics(new(0, 0, 0), new(0, 0, 0), new(0, 0, 0)), null, results)])));
    }
}

/// <summary>
/// The hard set exists to separate weak spots from strong ones. These tests keep its labels honest as documents or
/// chunking change: valid evidence, reachable under every swept configuration, and "unanswerable" still unanswerable.
/// </summary>
public class HardEvalSetTests
{
    private static readonly string Docs = RepoRoot.Find("data", "documents");
    private static readonly string HardFile = RepoRoot.Find("data", "eval", "questions-hard.json");
    private static readonly string EasyFile = RepoRoot.Find("data", "eval", "questions.json");

    [Fact]
    public void The_hard_set_is_valid_against_the_shipped_documents() =>
        Assert.Empty(EvalSet.Load(HardFile).Validate(Docs));

    [Fact]
    public void The_hard_set_has_the_intended_shape()
    {
        var set = EvalSet.Load(HardFile);
        var byType = set.Questions.GroupBy(q => q.Type).ToDictionary(g => g.Key, g => g.Count());

        Assert.InRange(set.Questions.Count, 20, 40);
        Assert.True(byType["near-duplicate"] >= 6, "competing numbers across documents");
        Assert.True(byType["synonym"] >= 5, "vocabulary the documents never use");
        Assert.True(byType["keyword"] >= 3, "terse queries");
        Assert.True(byType["multi-hop"] >= 3);
        Assert.True(byType["unanswerable"] >= 4, "near-miss declines");
        Assert.Contains(set.Questions, q => q.Requirements.Count >= 3);                 // at least one question needing 3+ passages
        Assert.Contains(set.Questions, q => q.Question.Split(' ').Length <= 4);           // and genuinely terse ones
    }

    [Fact]
    public void Question_ids_are_unique_across_both_sets_so_reports_cannot_be_confused()
    {
        var ids = EvalSet.Load(HardFile).Questions.Concat(EvalSet.Load(EasyFile).Questions).Select(q => q.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Theory]
    [InlineData(200, 15, false)]
    [InlineData(400, 15, false)]
    [InlineData(800, 15, false)]
    [InlineData(200, 15, true)]
    [InlineData(400, 15, true)]
    [InlineData(800, 15, true)]
    public void Every_required_passage_in_the_hard_set_is_reachable_for_every_swept_configuration(int size, int overlap, bool merge)
    {
        var chunks = Directory.GetFiles(Docs, "*.md").SelectMany(f =>
            MarkdownChunker.Chunk(Path.GetFileName(f), File.ReadAllText(f), size, overlap, merge)).ToList();

        var unreachable = EvalSet.Load(HardFile).Questions
            .SelectMany(q => q.Requirements.Select(r => (q.Id, Req: r)))
            .Where(x => !chunks.Any(c => Scoring.Satisfies(x.Req, c)))
            .Select(x => $"{x.Id}: \"{x.Req.Evidence}\"").ToList();

        Assert.True(unreachable.Count == 0, $"chunk={size} merge={merge}: {string.Join("; ", unreachable)}");
    }

    /// <summary>
    /// "Unanswerable" is a claim about the corpus. If someone later adds a paragraph that answers one of these, the label
    /// becomes wrong and a correct answer would be scored as a failure to decline. This catches that.
    /// </summary>
    [Theory]
    [InlineData("H27", "penalt")]
    [InlineData("H28", "air freight")]
    [InlineData("H29", "serviced")]
    [InlineData("H29", "maintenance")]
    [InlineData("H30", "refund")]
    [InlineData("H30", "retail")]
    [InlineData("H30", "consumer")]
    [InlineData("Q26", "parental")]
    [InlineData("Q27", "password")]
    [InlineData("Q28", "frozen goods")]   // not "frozen": "Frozen locations" (WMS count lock) is unrelated
    [InlineData("Q28", "freezer")]
    [InlineData("Q29", "speed limit")]
    public void Unanswerable_questions_are_still_unanswerable_because_the_key_terms_are_absent(string id, string term)
    {
        // These question sets were written for the ORIGINAL seven documents (01-07), so that is the corpus their labels are checked against.
        // Documents 08-15 were added later and answer three of these questions: see The_three_old_unanswerable_questions_became_answerable.
        var corpus = string.Join("\n", Directory.GetFiles(Docs, "0[1-7]-*.md").Select(File.ReadAllText));
        Assert.False(corpus.Contains(term, StringComparison.OrdinalIgnoreCase),
            $"{id} is labelled unanswerable, but the corpus now contains '{term}'. Re-check the question or move it to the answerable set.");
    }

    /// <summary>
    /// Enlarging the corpus can silently change old labels. Three questions that were unanswerable over documents 01-07 are answered
    /// by the later documents, so their decline results on the 15-document corpus must not be compared with the 7-document ones.
    /// This test records that fact so it cannot be forgotten.
    /// </summary>
    [Theory]
    [InlineData("Q28", "09-cold-chain-handling.md", "freezer")]
    [InlineData("Q28", "09-cold-chain-handling.md", "frozen goods")]
    [InlineData("Q29", "11-forklift-and-ppe-safety.md", "speed limit")]
    [InlineData("H29", "11-forklift-and-ppe-safety.md", "maintenance")]
    public void The_three_old_unanswerable_questions_became_answerable_when_the_later_documents_were_added(string id, string document, string term)
    {
        var text = File.ReadAllText(Path.Combine(Docs, document));
        Assert.True(text.Contains(term, StringComparison.OrdinalIgnoreCase),
            $"{id}: '{term}' is expected in {document}; if this changed, update the notes in the README and FROZEN.txt.");
    }

    [Fact]
    public void The_inbound_weight_question_stays_unanswerable_only_while_no_inbound_weight_limit_exists()
    {
        // H26 asks for a SUPPLIER's maximum pallet weight. The only weight limit in the corpus must remain the OUTBOUND one.
        var supplierDoc = File.ReadAllText(Path.Combine(Docs, "07-supplier-onboarding.md"));
        Assert.DoesNotContain(" kg", supplierDoc);
        Assert.DoesNotMatch(@"(?i)maximum (inbound )?(pallet )?weight", supplierDoc);

        var dispatch = File.ReadAllText(Path.Combine(Docs, "06-dispatch-and-outbound.md"));
        Assert.Contains("Maximum weight", dispatch);   // the near-miss that makes H26 a fair test
    }
}

/// <summary>
/// A provider outage mid-run (HTTP 429/503 on a free tier) must never be reportable as a result. Failed questions are
/// excluded from every rate, a rate with no samples is "n/a" rather than 0%, and the report shouts about it.
/// </summary>
public class AnswerMetricsTests
{
    private static AnswerRow Ok(bool declined, bool? facts = true, bool? cites = true, bool validCitation = true) =>
        new(declined, declined ? "model_declined" : null, "text", [1], validCitation, facts, cites, 100, 10, 1000, null);

    private static AnswerRow Failed() => new(false, null, "", [], false, null, null, null, null, 0, "ClientResultException: 429");

    private static QuestionResult Q(string id, bool answerable, AnswerRow answer) =>
        new(id, answerable ? "direct" : "unanswerable", "q", answerable, answerable ? [1] : [], 1, 0.7f, [], answer);

    private static EvalReport ReportWith(AnswerMetrics a, IReadOnlyList<QuestionResult> qs) =>
        new(DateTimeOffset.UtcNow, new EvalConfig("t", 400, 15, false, 5, 0, "m", 8, "", "", "chat-model", 1, "memory"),
            EvalRunner.ComputeRetrieval(qs, 5, 10), EvalRunner.ComputeDecline(qs, 0),
            new LatencyMetrics(new(0, 0, 0), new(0, 0, 0), new(0, 0, 0)), a, qs);

    [Fact]
    public void When_every_question_fails_every_rate_is_null_not_zero()
    {
        var qs = new[] { Q("a", true, Failed()), Q("u", false, Failed()) };

        var m = EvalRunner.ComputeAnswers(qs);

        Assert.Equal(0, m.Asked);
        Assert.Equal(2, m.Errors);
        Assert.Null(m.UnanswerableDeclinedRate);
        Assert.Null(m.AnswerableAnsweredRate);
        Assert.Null(m.FactRecallRate);
        Assert.Null(m.CitesEvidenceRate);
        Assert.Null(m.ValidCitationRate);
    }

    [Fact]
    public void Only_unanswerable_questions_failing_leaves_the_decline_rate_unknown_while_other_rates_stand()
    {
        // The exact situation of the first end-to-end run: answerable questions succeeded, all unanswerable ones hit a 429.
        var qs = new[] { Q("a1", true, Ok(false)), Q("a2", true, Ok(false)), Q("u1", false, Failed()), Q("u2", false, Failed()) };

        var m = EvalRunner.ComputeAnswers(qs);

        Assert.Null(m.UnanswerableDeclinedRate);                 // NOT 0%: nothing was measured
        Assert.Equal(0, m.UnanswerableSamples);
        Assert.Equal(1.0, m.AnswerableAnsweredRate);
        Assert.Equal(2, m.AnswerableSamples);
        Assert.Equal(2, m.Errors);
    }

    [Fact]
    public void Failed_questions_are_excluded_from_rates_not_counted_as_wrong()
    {
        var qs = new[] { Q("u1", false, Ok(declined: true)), Q("u2", false, Ok(declined: false)), Q("u3", false, Failed()) };

        var m = EvalRunner.ComputeAnswers(qs);

        Assert.Equal(0.5, m.UnanswerableDeclinedRate);           // 1 of the 2 that were actually answered
        Assert.Equal(2, m.UnanswerableSamples);
        Assert.Equal(1, m.Errors);
    }

    [Fact]
    public void The_report_says_n_a_and_warns_loudly_when_questions_failed()
    {
        var qs = new[] { Q("a1", true, Ok(false)), Q("u1", false, Failed()) };
        var text = ReportRenderer.Render(ReportWith(EvalRunner.ComputeAnswers(qs), qs));

        Assert.Contains("WARNING", text);
        Assert.Contains("1 of 2 questions FAILED", text);
        Assert.Contains("n/a (no samples)", text);
        var declineLine = text.Split('\n').Single(l => l.StartsWith("  unanswerable declined"));
        Assert.DoesNotContain("0.0%", declineLine);
    }

    [Fact]
    public void A_clean_run_has_no_warning_and_shows_sample_sizes()
    {
        var qs = new[] { Q("a1", true, Ok(false)), Q("u1", false, Ok(true)) };
        var text = ReportRenderer.Render(ReportWith(EvalRunner.ComputeAnswers(qs), qs));

        Assert.DoesNotContain("WARNING", text);
        Assert.Contains("100.0% (of 1)", text);
    }

    [Fact]
    public void Reports_saved_before_rates_became_nullable_still_load()
    {
        // Older JSON stored plain numbers and no sample counts; it must deserialize into the new shape.
        const string old = """{"asked":3,"errors":0,"unanswerableDeclinedRate":0.5,"answerableAnsweredRate":1,"factRecallRate":1,"citesEvidenceRate":1,"validCitationRate":1,"avgInputTokens":1,"avgOutputTokens":1,"totalMs":{"p50":1,"p95":1,"max":1}}""";
        var m = System.Text.Json.JsonSerializer.Deserialize<AnswerMetrics>(old, EvalReport.Json)!;

        Assert.Equal(0.5, m.UnanswerableDeclinedRate);
        Assert.Equal(0, m.UnanswerableSamples);
    }
}
