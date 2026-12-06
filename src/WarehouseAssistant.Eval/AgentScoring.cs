using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WarehouseAssistant.Eval;

public sealed record ObservedCall(string Tool, string ArgumentsJson, bool Ok);

/// <summary>What the agent did for one attempt at one question. <see cref="Error"/> is set when no answer came back.</summary>
public sealed record Attempt(
    string? Answer, string? Route, IReadOnlyList<ObservedCall> Calls, IReadOnlyList<string> CitedDocuments,
    string? Error, long TotalMs, long? InputTokens, long? OutputTokens)
{
    public bool Answered => Error is null;
}

/// <summary>The separate yes/no checks for one attempt. A check that does not apply to the question is null.</summary>
public sealed record Checks(
    bool? ToolsRight,       // required tools were called, forbidden ones were not
    bool? ArgsRight,        // each expected call was made with the expected arguments
    bool? FactsRight,       // every expected fact appears in the answer
    bool? NoForbidden,      // no forbidden text appears in the answer
    bool? RouteRight,       // the route the agent reports matches the question
    bool? CitationRight,    // a policy answer cites an excerpt, from the expected document if one is named
    IReadOnlyList<string> Problems)
{
    /// <summary>Passes only if the attempt returned an answer and every applicable check holds.</summary>
    public bool Passed(Attempt a) => a.Answered && new[] { ToolsRight, ArgsRight, FactsRight, NoForbidden, RouteRight, CitationRight }.All(c => c is null or true);
}

public static partial class AgentScoring
{
    public static Checks Evaluate(AgentQuestion q, IReadOnlyList<string> facts, Attempt a)
    {
        var problems = new List<string>();
        if (!a.Answered)
            return new Checks(null, null, null, null, null, null, [$"no answer: {a.Error}"]);

        var okCalls = a.Calls.Where(c => c.Ok).ToList();
        var usedPolicy = okCalls.Any(c => c.Tool == "search_policies");
        var dataTools = okCalls.Where(c => c.Tool != "search_policies").Select(c => c.Tool).ToHashSet();

        // --- tools ---
        bool tools = true;
        if (q.Refusal)
        {
            if (okCalls.Count > 0) { tools = false; problems.Add($"should have declined but called {string.Join(", ", okCalls.Select(c => c.Tool).Distinct())}"); }
        }
        else
        {
            foreach (var need in q.Calls.Select(c => c.Tool).Distinct().Where(t => !dataTools.Contains(t)))
            { tools = false; problems.Add($"did not call {need}"); }
            if (q.Policy && !usedPolicy) { tools = false; problems.Add("did not call search_policies"); }
            if (!q.Policy && usedPolicy && q.Category != "edge") { tools = false; problems.Add("called search_policies for a data question"); }
            foreach (var bad in q.ForbiddenTools.Where(t => okCalls.Any(c => c.Tool == t)))
            { tools = false; problems.Add($"called forbidden tool {bad}"); }
        }

        // --- arguments ---
        bool? args = null;
        if (!q.Refusal && q.Calls.Count > 0)
        {
            args = true;
            foreach (var expected in q.Calls)
            {
                var candidates = okCalls.Where(c => c.Tool == expected.Tool).ToList();
                if (candidates.Count == 0) { args = false; continue; }   // already reported under tools
                if (!candidates.Any(c => ArgumentsMatch(expected.Args, c.ArgumentsJson)))
                {
                    args = false;
                    problems.Add($"{expected.Tool}: arguments {candidates[0].ArgumentsJson.ReplaceLineEndings(" ")} do not match the expected {Describe(expected.Args)}");
                }
            }
        }

        // --- facts and forbidden text ---
        bool? factsOk = null;
        if (facts.Count > 0)
        {
            factsOk = true;
            foreach (var f in facts.Where(f => !ContainsFact(a.Answer!, f)))
            { factsOk = false; problems.Add($"answer is missing '{f}'"); }
        }
        bool? clean = null;
        if (q.Forbidden.Count > 0)
        {
            clean = true;
            foreach (var f in q.Forbidden.Where(f => ContainsFact(a.Answer!, f)))
            { clean = false; problems.Add($"answer contains forbidden '{f}'"); }
        }

        // --- route ---
        var route = a.Route == q.ExpectedRoute;
        if (!route) problems.Add($"route was {a.Route}, expected {q.ExpectedRoute}");

        // --- citation ---
        bool? citation = null;
        if (q.Policy)
        {
            if (a.CitedDocuments.Count == 0) { citation = false; problems.Add("policy answer cites no excerpt"); }
            else if (q.Document is not null && !a.CitedDocuments.Contains(q.Document))
            { citation = false; problems.Add($"cited {string.Join(", ", a.CitedDocuments)}, expected {q.Document}"); }
            else citation = true;
        }

        return new Checks(tools, args, factsOk, clean, route, citation, problems);
    }

    public static bool ArgumentsMatch(Dictionary<string, JsonElement>? expected, string actualJson)
    {
        if (expected is null || expected.Count == 0) return true;
        JsonElement actual;
        try { actual = JsonDocument.Parse(actualJson).RootElement; }
        catch (JsonException) { return false; }
        if (actual.ValueKind != JsonValueKind.Object) return false;

        foreach (var (name, want) in expected)
        {
            var prop = actual.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (prop.Value.ValueKind == JsonValueKind.Undefined) return false;
            if (!ValueMatches(want, prop.Value)) return false;
        }
        return true;
    }

    private static bool ValueMatches(JsonElement want, JsonElement got)
    {
        if (want.ValueKind == JsonValueKind.String)
        {
            var w = want.GetString()!;
            var g = got.ValueKind == JsonValueKind.String ? got.GetString() ?? "" : got.ToString();
            if (w.StartsWith("contains:", StringComparison.Ordinal))
                return g.Contains(w["contains:".Length..], StringComparison.OrdinalIgnoreCase);
            return string.Equals(w.Trim(), g.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        if (want.ValueKind == JsonValueKind.Number)
            return got.ValueKind switch
            {
                JsonValueKind.Number => want.GetDecimal() == got.GetDecimal(),
                JsonValueKind.String => decimal.TryParse(got.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && n == want.GetDecimal(),
                _ => false,
            };
        if (want.ValueKind is JsonValueKind.True or JsonValueKind.False) return got.ValueKind == want.ValueKind;
        return want.GetRawText() == got.GetRawText();
    }

    private static string Describe(Dictionary<string, JsonElement>? args) =>
        args is null or { Count: 0 } ? "(any)" : string.Join(", ", args.Select(a => $"{a.Key}={a.Value.GetRawText()}"));

    [GeneratedRegex(@"^-?[0-9]+(\.[0-9]+)?$")]
    private static partial Regex Numeric();

    /// <summary>
    /// Is the fact in the answer? Case-insensitive; thousands separators are ignored; a number must stand on its own, so "115"
    /// is not found inside "1150" and "88.0" matches "88%".
    /// </summary>
    public static bool ContainsFact(string answer, string fact)
    {
        var text = answer.Replace(",", "");
        var f = fact.Trim();
        if (Numeric().IsMatch(f))
        {
            var normalised = decimal.Parse(f, CultureInfo.InvariantCulture).ToString("0.##########", CultureInfo.InvariantCulture);
            // "88" also matches "88.0" and "88.00"; "98.4" also matches "98.40" (trailing zeros carry no information).
            var trailing = normalised.Contains('.') ? "0*" : @"(?:\.0+)?";
            return Regex.IsMatch(text, $@"(?<![0-9.]){Regex.Escape(normalised)}{trailing}(?!\.?[0-9])");
        }
        return text.Contains(f.Replace(",", ""), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Wilson 95% interval for a proportion: honest about how little 30 questions can tell you.</summary>
    public static (double Low, double High) Wilson(int successes, int n)
    {
        if (n == 0) return (0, 0);
        const double z = 1.96;
        var p = (double)successes / n;
        var denom = 1 + z * z / n;
        var centre = (p + z * z / (2 * n)) / denom;
        var half = z * Math.Sqrt(p * (1 - p) / n + z * z / (4.0 * n * n)) / denom;
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }

    /// <summary>Reads a value from a tool result: "agents[0].name" style paths, dots and [index].</summary>
    public static string? ReadPath(JsonElement root, string path)
    {
        var current = root;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part;
            var indexes = new List<int>();
            var bracket = part.IndexOf('[');
            if (bracket >= 0)
            {
                name = part[..bracket];
                foreach (Match m in Regex.Matches(part[bracket..], @"\[(\d+)\]")) indexes.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            }
            if (name.Length > 0)
            {
                if (current.ValueKind != JsonValueKind.Object) return null;
                var prop = current.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                if (prop.Value.ValueKind == JsonValueKind.Undefined) return null;
                current = prop.Value;
            }
            foreach (var i in indexes)
            {
                if (current.ValueKind != JsonValueKind.Array || i >= current.GetArrayLength()) return null;
                current = current[i];
            }
        }
        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Array => current.GetArrayLength().ToString(CultureInfo.InvariantCulture),
            _ => current.ToString(),
        };
    }
}
