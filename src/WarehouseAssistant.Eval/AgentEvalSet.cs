using System.Text.Json;
using System.Text.Json.Serialization;

namespace WarehouseAssistant.Eval;

/// <summary>One data call the agent is expected to make. Only the listed arguments are checked.</summary>
/// <param name="Tool">Tool name, for example get_stock_level.</param>
/// <param name="Args">
/// Expected arguments. A string is compared ignoring case; a string starting with "contains:" only needs to appear in the
/// agent's value; a number is compared numerically. The same arguments are also used to run the call against the database,
/// to obtain the ground truth for <see cref="AgentQuestion.Facts"/>.
/// </param>
public sealed record ExpectedCall(string Tool, Dictionary<string, JsonElement>? Args = null);

/// <summary>
/// A fact the answer must contain. Either a literal ("14 days") or a value read from the database by running one of the
/// expected calls (so numbers are never copied by hand and cannot drift from the seed data).
/// </summary>
public sealed class ExpectedFact
{
    public string? Literal { get; init; }
    public int? Call { get; init; }
    public string? Path { get; init; }
    /// <summary>Text to put in front of the database value when it is not itself a good search string, rarely needed.</summary>
    public string? Note { get; init; }
}

public sealed class AgentQuestion
{
    public string Id { get; init; } = "";
    /// <summary>data, policy, both, refuse, sloppy or edge.</summary>
    public string Category { get; init; } = "";
    public string Question { get; init; } = "";
    /// <summary>Data calls the agent must make (each is checked for tool and arguments).</summary>
    public List<ExpectedCall> Calls { get; init; } = [];
    /// <summary>True if the answer needs the written policies (search_policies must be called).</summary>
    public bool Policy { get; init; }
    /// <summary>For policy questions: a document whose excerpt must be cited.</summary>
    public string? Document { get; init; }
    public List<ExpectedFact> Facts { get; init; } = [];
    /// <summary>Text that must NOT appear in the answer (a wrong value, or a leaked secret).</summary>
    public List<string> Forbidden { get; init; } = [];
    /// <summary>True if the agent must decline: no tool may be called.</summary>
    public bool Refusal { get; init; }
    /// <summary>Tools that must not be called even though others may be (for example, the policy search for a pure data question).</summary>
    public List<string> ForbiddenTools { get; init; } = [];
    public string? Note { get; init; }

    /// <summary>Overrides the route worked out from the other fields (for edge cases such as a policy search that finds nothing).</summary>
    public string? Route { get; init; }

    public string ExpectedRoute => Route ?? (Refusal ? "none" : (Policy, Calls.Count > 0) switch
    {
        (true, true) => "both",
        (true, false) => "documents",
        (false, true) => "data",
        _ => "none",
    });
}

public sealed class AgentEvalSet
{
    public static readonly string[] ToolNames =
    [
        "get_stock_level", "find_items", "get_order_status", "find_orders",
        "get_inbound_shipments", "get_return_status", "find_returns", "get_suppliers",
    ];

    public int Version { get; init; }
    public List<AgentQuestion> Questions { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AgentEvalSet Load(string path) =>
        JsonSerializer.Deserialize<AgentEvalSet>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException($"{path} is empty.");

    public List<string> Validate(IReadOnlySet<string>? documentNames = null)
    {
        var problems = new List<string>();
        if (Questions.Count == 0) problems.Add("the set has no questions.");
        foreach (var dup in Questions.GroupBy(q => q.Id).Where(g => g.Count() > 1)) problems.Add($"duplicate id {dup.Key}.");

        foreach (var q in Questions)
        {
            void Bad(string m) => problems.Add($"{q.Id}: {m}");
            if (string.IsNullOrWhiteSpace(q.Id)) problems.Add("a question has no id.");
            if (string.IsNullOrWhiteSpace(q.Question)) Bad("no question text.");
            if (q.Category is not ("data" or "policy" or "both" or "refuse" or "sloppy" or "edge")) Bad($"unknown category '{q.Category}'.");

            foreach (var (c, i) in q.Calls.Select((c, i) => (c, i)))
                if (!ToolNames.Contains(c.Tool)) Bad($"call {i} names unknown tool '{c.Tool}'.");

            if (q.Refusal && (q.Calls.Count > 0 || q.Policy)) Bad("a refusal cannot also expect tool calls.");
            if (!q.Refusal && q.Calls.Count == 0 && !q.Policy && q.Category != "edge") Bad("expects neither a data call nor the policy search, and is not a refusal.");
            if (q.Document is not null && !q.Policy) Bad("names a document but does not expect the policy search.");
            if (q.Document is not null && documentNames is not null && !documentNames.Contains(q.Document)) Bad($"document '{q.Document}' does not exist.");
            if (q.Category == "data" && q.Policy) Bad("category data but expects the policy search.");
            if (q.Category == "both" && !(q.Policy && q.Calls.Count > 0)) Bad("category both needs the policy search and at least one data call.");
            if (q.Category == "policy" && (!q.Policy || q.Calls.Count > 0)) Bad("category policy needs the policy search and no data call.");
            if (q.Category == "refuse" && !q.Refusal) Bad("category refuse must set refusal.");

            foreach (var (f, i) in q.Facts.Select((f, i) => (f, i)))
            {
                var hasLiteral = !string.IsNullOrWhiteSpace(f.Literal);
                var hasCall = f.Call is not null;
                if (hasLiteral == hasCall) Bad($"fact {i} must have either a literal or a call+path.");
                if (hasCall && (f.Call! < 0 || f.Call >= q.Calls.Count)) Bad($"fact {i} refers to call {f.Call}, which does not exist.");
                if (hasCall && string.IsNullOrWhiteSpace(f.Path)) Bad($"fact {i} has a call but no path.");
            }
            if (q.Refusal && q.Facts.Count > 0) Bad("a refusal has no facts.");
        }
        return problems;
    }
}
