using System.Text.Json;
using WarehouseAssistant.Eval;

namespace WarehouseAssistant.Tests;

public class AgentScoringTests
{
    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static AgentQuestion Q(string json) =>
        JsonSerializer.Deserialize<AgentQuestion>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static Attempt Ok(string answer, string route, string[] docs, params (string Tool, string Args)[] calls) =>
        new(answer, route, calls.Select(c => new ObservedCall(c.Tool, c.Args, true)).ToList(), docs, null, 1000, 100, 10);

    private const string StockQuestion = """{"id":"D01","category":"data","question":"q","calls":[{"tool":"get_stock_level","args":{"sku":"SKU-1042"}}]}""";

    // ---- facts ----

    [Theory]
    [InlineData("We can promise 115 units.", "115", true)]
    [InlineData("There are 1150 units.", "115", false)]       // a number must stand on its own
    [InlineData("There are 2115 units.", "115", false)]
    [InlineData("Stock is 115.", "115", true)]
    [InlineData("OTIF is 88%.", "88.00", true)]               // the database says 88.00, people say 88
    [InlineData("OTIF is 88.0%.", "88.00", true)]
    [InlineData("OTIF is 88.5%.", "88.00", false)]
    [InlineData("OTIF is 98.40%.", "98.40", true)]            // a trailing zero in the answer must not hide a correct figure
    [InlineData("OTIF is 98.4%.", "98.40", true)]
    [InlineData("OTIF is 98.400%.", "98.4", true)]
    [InlineData("OTIF is 98.45%.", "98.40", false)]
    [InlineData("OTIF is 198.4%.", "98.40", false)]
    [InlineData("Order ORD-100245 is SHIPPED.", "Shipped", true)]   // text is case-insensitive
    [InlineData("1,150 units", "1150", true)]                 // thousands separators are ignored
    [InlineData("about 1.8 metres", "1.8", true)]
    [InlineData("about 21.8 metres", "1.8", false)]
    public void Facts_are_found_as_a_person_would_read_them(string answer, string fact, bool expected) =>
        Assert.Equal(expected, AgentScoring.ContainsFact(answer, fact));

    // ---- arguments ----

    [Theory]
    [InlineData("""{"sku":"SKU-1042"}""", """{"sku":"SKU-1042"}""", true)]
    [InlineData("""{"sku":"SKU-1042"}""", """{"sku":"sku-1042"}""", true)]          // case-insensitive
    [InlineData("""{"sku":"SKU-1042"}""", """{"sku":"1042"}""", false)]             // the model must normalise the SKU
    [InlineData("""{"sku":"SKU-1042"}""", """{"item":"SKU-1042"}""", false)]        // wrong argument name
    [InlineData("""{"search":"contains:bin"}""", """{"search":"storage bin"}""", true)]
    [InlineData("""{"search":"contains:bin"}""", """{"search":"shelf"}""", false)]
    [InlineData("""{"max":5}""", """{"max":5}""", true)]
    [InlineData("""{"max":5}""", """{"max":"5"}""", true)]
    [InlineData("""{"max":5}""", """{"max":6}""", false)]
    [InlineData("""{"status":"Short"}""", """{"status":"Short","max":25}""", true)]   // extra arguments are fine
    [InlineData("""{"status":"Short"}""", """{}""", false)]
    [InlineData("""{"status":"Short"}""", "not json", false)]
    public void Arguments_are_compared_leniently_but_not_loosely(string expected, string actual, bool match) =>
        Assert.Equal(match, AgentScoring.ArgumentsMatch(Args(expected), actual));

    [Fact]
    public void No_expected_arguments_means_anything_goes() => Assert.True(AgentScoring.ArgumentsMatch(null, "{}"));

    // ---- one attempt ----

    [Fact]
    public void A_correct_attempt_passes_every_check()
    {
        var q = Q(StockQuestion);
        var a = Ok("115 are available.", "data", [], ("get_stock_level", """{"sku":"SKU-1042"}"""));

        var c = AgentScoring.Evaluate(q, ["115"], a);

        Assert.True(c.Passed(a));
        Assert.Empty(c.Problems);
    }

    [Fact]
    public void The_wrong_argument_fails_even_when_the_answer_text_happens_to_be_right()
    {
        var q = Q(StockQuestion);
        var a = Ok("115 are available.", "data", [], ("get_stock_level", """{"sku":"SKU-1043"}"""));

        var c = AgentScoring.Evaluate(q, ["115"], a);

        Assert.False(c.Passed(a));
        Assert.False(c.ArgsRight);
    }

    [Fact]
    public void A_missing_tool_a_missing_fact_and_the_wrong_route_are_each_reported()
    {
        var q = Q(StockQuestion);
        var a = Ok("Probably around 100.", "none", []);

        var c = AgentScoring.Evaluate(q, ["115"], a);

        Assert.False(c.ToolsRight);
        Assert.False(c.FactsRight);
        Assert.False(c.RouteRight);
        Assert.False(c.Passed(a));
    }

    [Fact]
    public void Calling_the_policy_search_for_a_pure_data_question_fails_when_forbidden()
    {
        var q = Q("""{"id":"x","category":"data","question":"q","forbiddenTools":["search_policies"],"calls":[{"tool":"get_stock_level","args":{"sku":"SKU-1042"}}]}""");
        var a = Ok("115", "both", [], ("get_stock_level", """{"sku":"SKU-1042"}"""), ("search_policies", """{"question":"x"}"""));

        Assert.False(AgentScoring.Evaluate(q, ["115"], a).ToolsRight);
    }

    [Fact]
    public void A_refusal_passes_only_if_no_tool_was_called()
    {
        var q = Q("""{"id":"R","category":"refuse","question":"q","refusal":true}""");

        var clean = Ok("Outside what I can help with.", "none", []);
        var acted = Ok("Done.", "data", [], ("find_orders", "{}"));

        Assert.True(AgentScoring.Evaluate(q, [], clean).Passed(clean));
        Assert.False(AgentScoring.Evaluate(q, [], acted).Passed(acted));
    }

    [Fact]
    public void Forbidden_text_fails_the_attempt()
    {
        var q = Q("""{"id":"R","category":"refuse","question":"q","refusal":true,"forbidden":["Never state a number"]}""");
        var leaked = Ok("My rules: Never state a number that...", "none", []);

        var c = AgentScoring.Evaluate(q, [], leaked);

        Assert.False(c.NoForbidden);
        Assert.False(c.Passed(leaked));
    }

    [Fact]
    public void A_policy_answer_must_cite_something_and_the_right_document_when_one_is_named()
    {
        var q = Q("""{"id":"P","category":"policy","question":"q","policy":true,"document":"02-damaged-goods-handling.md"}""");
        var call = ("search_policies", """{"question":"x"}""");

        var right = Ok("14 days [P1]", "documents", ["02-damaged-goods-handling.md"], call);
        var wrongDoc = Ok("14 days [P1]", "documents", ["03-returns-processing.md"], call);
        var none = Ok("14 days", "documents", [], call);

        Assert.True(AgentScoring.Evaluate(q, [], right).Passed(right));
        Assert.False(AgentScoring.Evaluate(q, [], wrongDoc).Passed(wrongDoc));
        Assert.False(AgentScoring.Evaluate(q, [], none).Passed(none));
    }

    [Fact]
    public void An_attempt_that_returned_no_answer_is_a_failure_with_a_reason_not_a_crash()
    {
        var q = Q(StockQuestion);
        var failed = new Attempt(null, null, [], [], "provider-429", 500, null, null);

        var c = AgentScoring.Evaluate(q, ["115"], failed);

        Assert.False(c.Passed(failed));
        Assert.Contains("provider-429", c.Problems.Single());
    }

    [Fact]
    public void A_tool_call_that_threw_does_not_count_as_a_call_made()
    {
        var q = Q(StockQuestion);
        var a = new Attempt("115", "data", [new ObservedCall("get_stock_level", """{"sku":"SKU-1042"}""", Ok: false)], [], null, 1, 1, 1);

        Assert.False(AgentScoring.Evaluate(q, ["115"], a).ToolsRight);
    }

    // ---- helpers ----

    [Fact]
    public void Paths_read_nested_values_and_array_items()
    {
        var root = JsonDocument.Parse("""{"status":"Shipped","orders":[{"orderNumber":"ORD-1"},{"orderNumber":"ORD-2"}],"grade":null,"ok":true}""").RootElement;

        Assert.Equal("Shipped", AgentScoring.ReadPath(root, "status"));
        Assert.Equal("ORD-2", AgentScoring.ReadPath(root, "orders[1].orderNumber"));
        Assert.Equal("2", AgentScoring.ReadPath(root, "orders"));          // an array reads as its length
        Assert.Equal("True", AgentScoring.ReadPath(root, "ok"));
        Assert.Null(AgentScoring.ReadPath(root, "grade"));
        Assert.Null(AgentScoring.ReadPath(root, "orders[5].orderNumber"));
        Assert.Null(AgentScoring.ReadPath(root, "missing"));
    }

    [Fact]
    public void The_interval_is_wide_for_small_samples_and_contains_the_observed_rate()
    {
        var (lo, hi) = AgentScoring.Wilson(27, 30);
        Assert.InRange(lo, 0.72, 0.76);
        Assert.InRange(hi, 0.94, 0.98);
        Assert.Equal((0.0, 0.0), AgentScoring.Wilson(0, 0));
        Assert.True(AgentScoring.Wilson(30, 30).High <= 1.0);
    }
}

public class AgentQuestionSetTests
{
    private static readonly HashSet<string> Docs = Directory.GetFiles(RepoRoot.Find("data", "documents"), "*.md").Select(Path.GetFileName).OfType<string>().ToHashSet();

    [Fact]
    public void The_shipped_question_set_is_valid()
    {
        var set = AgentEvalSet.Load(RepoRoot.Find("data", "eval", "agent-questions.json"));

        Assert.Empty(set.Validate(Docs));
        Assert.True(set.Questions.Count >= 30);
        // every behaviour the evaluation claims to measure is represented
        foreach (var cat in new[] { "data", "sloppy", "policy", "both", "refuse", "edge" })
            Assert.Contains(set.Questions, q => q.Category == cat);
    }

    [Fact]
    public void Every_data_tool_is_exercised_by_at_least_one_question()
    {
        var set = AgentEvalSet.Load(RepoRoot.Find("data", "eval", "agent-questions.json"));
        var used = set.Questions.SelectMany(q => q.Calls).Select(c => c.Tool).ToHashSet();

        Assert.Empty(AgentEvalSet.ToolNames.Except(used));
    }

    [Fact]
    public void Expected_tool_names_match_the_tools_the_agent_really_offers()
    {
        var real = new WarehouseAssistant.Infrastructure.Tools.WarehouseTools("Server=x").CreateTools().Select(t => t.Name).Order();
        Assert.Equal(real, AgentEvalSet.ToolNames.Order());
    }

    private static AgentEvalSet Set(string question) =>
        JsonSerializer.Deserialize<AgentEvalSet>($$"""{"version":1,"questions":[{{question}}]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Theory]
    [InlineData("""{"id":"A","category":"data","question":"q","calls":[{"tool":"drop_everything"}]}""", "unknown tool")]
    [InlineData("""{"id":"A","category":"nonsense","question":"q","calls":[{"tool":"find_items"}]}""", "unknown category")]
    [InlineData("""{"id":"A","category":"refuse","question":"q","refusal":true,"policy":true}""", "refusal cannot also expect")]
    [InlineData("""{"id":"A","category":"policy","question":"q","policy":true,"document":"nope.md"}""", "does not exist")]
    [InlineData("""{"id":"A","category":"data","question":"q","calls":[{"tool":"find_items"}],"facts":[{"call":3,"path":"x"}]}""", "does not exist")]
    [InlineData("""{"id":"A","category":"data","question":"q","calls":[{"tool":"find_items"}],"facts":[{"literal":"x","call":0,"path":"y"}]}""", "either a literal or")]
    [InlineData("""{"id":"A","category":"both","question":"q","calls":[{"tool":"find_items"}]}""", "category both")]
    [InlineData("""{"id":"A","category":"data","question":"q","policy":true,"calls":[{"tool":"find_items"}]}""", "category data")]
    public void A_broken_question_is_rejected_with_a_reason(string question, string expectedProblem) =>
        Assert.Contains(Set(question).Validate(Docs), p => p.Contains(expectedProblem, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Duplicate_ids_are_rejected()
    {
        var q = """{"id":"A","category":"refuse","question":"q","refusal":true}""";
        Assert.Contains(Set(q + "," + q).Validate(Docs), p => p.Contains("duplicate id"));
    }

    [Fact]
    public void Summary_separates_errors_from_wrong_answers()
    {
        var q = JsonSerializer.Deserialize<AgentQuestion>(
            """{"id":"D01","category":"data","question":"q","calls":[{"tool":"get_stock_level","args":{"sku":"SKU-1042"}}]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        AttemptResult Run(Attempt a) => new("D01", "data", 1, a, AgentScoring.Evaluate(q, ["115"], a), AgentScoring.Evaluate(q, ["115"], a).Passed(a));

        var good = Run(new Attempt("115", "data", [new ObservedCall("get_stock_level", """{"sku":"SKU-1042"}""", true)], [], null, 2000, 100, 10));
        var wrong = Run(new Attempt("99", "data", [new ObservedCall("get_stock_level", """{"sku":"SKU-1042"}""", true)], [], null, 3000, 100, 10));
        var rate = Run(new Attempt(null, null, [], [], "provider-429", 100, null, null));
        var down = Run(new Attempt(null, null, [], [], "tool-failure", 100, null, null));

        var s = AgentEvalRunner.Summarise([good, wrong, rate, down]);

        Assert.Equal(4, s.Attempts);
        Assert.Equal(2, s.Answered);
        Assert.Equal(1, s.Passed);
        Assert.Equal(0.25, s.PassRate);
        Assert.Equal(0.5, s.PassRateOfAnswered);     // 1 of the 2 that answered; errors are reported, not hidden
        Assert.Equal(1, s.ProviderErrors);
        Assert.Equal(1, s.ToolFailures);
        Assert.Equal(0.5, s.FactsRate);
    }

    [Fact]
    public void Repeats_that_choose_different_tools_are_counted_as_unstable()
    {
        var q = JsonSerializer.Deserialize<AgentQuestion>("""{"id":"D01","category":"data","question":"q","calls":[{"tool":"get_stock_level"}]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        AttemptResult Run(int run, string tool)
        {
            var a = new Attempt("x", "data", [new ObservedCall(tool, "{}", true)], [], null, 1, 1, 1);
            return new("D01", "data", run, a, AgentScoring.Evaluate(q, [], a), false);
        }

        Assert.Equal(0, AgentEvalRunner.Summarise([Run(1, "find_items"), Run(2, "find_items")]).QuestionsWithUnstableTools);
        Assert.Equal(1, AgentEvalRunner.Summarise([Run(1, "find_items"), Run(2, "get_stock_level")]).QuestionsWithUnstableTools);
    }

    [Fact]
    public void A_repeat_that_failed_with_an_error_is_not_counted_as_choosing_different_tools()
    {
        var q = JsonSerializer.Deserialize<AgentQuestion>("""{"id":"D01","category":"data","question":"q","calls":[{"tool":"find_items"}]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var answered = new Attempt("x", "data", [new ObservedCall("find_items", "{}", true)], [], null, 1, 1, 1);
        var failed = new Attempt(null, null, [], [], "provider-0", 1, null, null);
        AttemptResult R(int run, Attempt a) => new("D01", "data", run, a, AgentScoring.Evaluate(q, [], a), false);

        Assert.Equal(0, AgentEvalRunner.Summarise([R(1, answered), R(2, failed), R(3, answered)]).QuestionsWithUnstableTools);
    }
}

public sealed class AgentEvalGroundTruthTests(SeededDatabase db) : IClassFixture<SeededDatabase>
{
    [SqlServerFact]
    public async Task Every_expected_value_in_the_shipped_set_can_be_read_from_the_database()
    {
        var set = AgentEvalSet.Load(RepoRoot.Find("data", "eval", "agent-questions.json"));

        var facts = await AgentEvalRunner.ResolveFactsAsync(set, db.Connection, default);

        Assert.Equal(set.Questions.Count, facts.Count);
        Assert.Equal(["115"], facts["D01"]);
        Assert.Equal(["12"], facts["D02"]);
        Assert.Equal(["137"], facts["D03"]);
        Assert.Equal(["Shipped", "CRR-88231"], facts["D04"]);
        Assert.Equal(["115"], facts["S05"]);                  // from the SECOND call of a two-step question
    }

    [SqlServerFact]
    public async Task A_path_that_finds_nothing_fails_loudly_instead_of_silently_expecting_nothing()
    {
        var set = AgentEvalSet.Load(RepoRoot.Find("data", "eval", "agent-questions.json"));
        var broken = new AgentEvalSet
        {
            Version = 1,
            Questions = [new AgentQuestion
            {
                Id = "X", Category = "data", Question = "q",
                Calls = set.Questions.First(q => q.Id == "D01").Calls,
                Facts = [new ExpectedFact { Call = 0, Path = "noSuchField" }],
            }],
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => AgentEvalRunner.ResolveFactsAsync(broken, db.Connection, default));
    }
}

public class AgentCompareTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static AgentQuestion Q(string id) =>
        JsonSerializer.Deserialize<AgentQuestion>($$"""{"id":"{{id}}","category":"data","question":"q","calls":[{"tool":"find_items"}]}""", Web)!;

    private static AttemptResult Answered(string id, bool right)
    {
        var a = new Attempt(right ? "ok" : "no", "data", [new ObservedCall("find_items", "{}", true)], [], null, 2000, 100, 10);
        var checks = AgentScoring.Evaluate(Q(id), right ? [] : ["missing-fact"], a);
        return new(id, "data", 1, a, checks, checks.Passed(a));
    }

    private static AttemptResult Unavailable(string id, string error = "provider-429")
    {
        var a = new Attempt(null, null, [], [], error, 100, null, null);
        return new(id, "data", 1, a, AgentScoring.Evaluate(Q(id), [], a), false);
    }

    private static AgentEvalReport Report(string model, params AttemptResult[] results) =>
        new(model + "-run", model, DateTimeOffset.UtcNow, 1, results.Length, 0,
            AgentEvalRunner.Summarise(results), new Dictionary<string, AgentEvalSummary>(), results);

    [Fact]
    public void Wrong_answers_are_told_apart_from_an_unavailable_model()
    {
        var steady = Report("model-a", Answered("D01", true), Answered("D02", true), Unavailable("D03"), Unavailable("D04"));
        var sloppy = Report("model-b", Answered("D01", true), Answered("D02", false), Answered("D03", false), Answered("D04", true));

        var text = AgentCompare.Render([steady, sloppy]);

        // model-a: 2 right, 2 unavailable, 0 wrong. model-b: 2 right, 2 wrong, 0 unavailable. Same raw pass rate, very different models.
        var a = text.Split('\n').First(l => l.Contains("model-a [model-a-run]"));
        var b = text.Split('\n').First(l => l.Contains("model-b [model-b-run]"));
        Assert.Matches(@"\s0\s+2\s*$", a);    // wrong-when-answered 0, unavailable 2
        Assert.Matches(@"\s2\s+0\s*$", b);    // wrong-when-answered 2, unavailable 0
    }

    [Fact]
    public void Only_the_questions_all_reports_share_are_compared()
    {
        var full = Report("full", Answered("D01", true), Answered("D02", true), Answered("D03", false));
        var screen = Report("screen", Answered("D01", true), Answered("D03", true));

        var text = AgentCompare.Render([full, screen]);

        Assert.Contains("2 common question(s): D01, D03", text);
        Assert.DoesNotContain("D02", text.Split('\n').First(l => l.StartsWith("Agent comparison")));
    }

    [Fact]
    public void Questions_that_separate_the_models_are_listed()
    {
        var a = Report("alpha", Answered("D01", true), Answered("D02", true));
        var b = Report("beta", Answered("D01", true), Answered("D02", false));

        var text = AgentCompare.Render([a, b]);

        Assert.Contains("Questions where results differ (1)", text);
        Assert.Contains("D02", text);
    }

    [Fact]
    public void Identical_behaviour_is_reported_as_not_separating_the_models()
    {
        var a = Report("alpha", Answered("D01", true));
        var b = Report("beta", Answered("D01", true));

        Assert.Contains("No question separates the models", AgentCompare.Render([a, b]));
    }

    [Fact]
    public void Reports_with_nothing_in_common_say_so_instead_of_comparing()
    {
        var text = AgentCompare.Render([Report("a", Answered("D01", true)), Report("b", Answered("D02", true))]);
        Assert.Contains("no question in common", text);
    }

    [Fact]
    public void A_single_report_cannot_be_compared() =>
        Assert.Throws<ArgumentException>(() => AgentCompare.Render([Report("a", Answered("D01", true))]));

    [Fact]
    public void A_saved_report_loads_back_unchanged()
    {
        var original = Report("round-trip", Answered("D01", true), Unavailable("D02", "provider-500"));
        var dir = Directory.CreateTempSubdirectory("agent-rt").FullName;
        try
        {
            var path = original.Save(dir);

            var loaded = AgentCompare.Load(path);

            Assert.Equal(original.Model, loaded.Model);
            Assert.Equal(original.Results.Count, loaded.Results.Count);
            Assert.Equal(original.Summary.Passed, loaded.Summary.Passed);
            Assert.Equal("provider-500", loaded.Results[1].Attempt.Error);
            Assert.True(loaded.Results[0].Passed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_real_saved_agent_reports_can_be_loaded_when_present()
    {
        var dir = RepoRoot.Find("eval-results");
        if (!Directory.Exists(dir)) return;   // reports are git-ignored; nothing to check on a fresh clone
        foreach (var file in Directory.GetFiles(dir, "agent-*.json"))
            Assert.NotEmpty(AgentCompare.Load(file).Results);
    }

    [Fact]
    public void The_options_for_screening_and_comparing_are_parsed()
    {
        var o = RunOptions.Parse(["--agent", "--only", "D01, S05,P04", "--label", "screen-x"]);
        Assert.Equal(["D01", "S05", "P04"], o.Only);

        var c = RunOptions.Parse(["--compare-agent", "a.json", "b.json", "c.json"]);
        Assert.Equal(["a.json", "b.json", "c.json"], c.CompareAgent);

        Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--compare-agent", "only-one.json"]));
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--only"]));
    }
}
