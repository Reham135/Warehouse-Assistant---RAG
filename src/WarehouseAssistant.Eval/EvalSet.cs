using System.Text.Json;
using System.Text.RegularExpressions;

namespace WarehouseAssistant.Eval;

/// <summary>
/// A piece of text that answers a question: which document, which section (for humans and for the integrity check),
/// and a short verbatim phrase. A retrieved chunk "contains the evidence" if it comes from that document and its text
/// contains the phrase. Keying on text, not chunk ids, is what lets the same question set be reused across chunk
/// sizes, overlaps and merge settings.
/// </summary>
public sealed record EvidenceRef(string Document, string Section, string Evidence);

/// <param name="AlsoAccept">Other places that answer the same requirement equally well (the corpus overlaps on purpose).</param>
public sealed record Requirement(string Document, string Section, string Evidence, IReadOnlyList<EvidenceRef>? AlsoAccept = null)
{
    public IEnumerable<EvidenceRef> Alternatives()
    {
        yield return new EvidenceRef(Document, Section, Evidence);
        foreach (var a in AlsoAccept ?? []) yield return a;
    }
}

/// <param name="Expected">Everything that must be retrieved to answer fully. Two entries = the answer spans two places.
/// Empty = the corpus cannot answer this and the system should decline.</param>
/// <param name="AnswerContains">Facts (all required, case-insensitive) expected in a generated answer. Indicative only.</param>
public sealed record EvalQuestion(
    string Id,
    string Type,
    string Question,
    IReadOnlyList<Requirement>? Expected = null,
    IReadOnlyList<string>? AnswerContains = null)
{
    public IReadOnlyList<Requirement> Requirements => Expected ?? [];
    public bool Answerable => Requirements.Count > 0;
}

public sealed record EvalSet(int Version, IReadOnlyList<EvalQuestion> Questions)
{
    public static readonly IReadOnlySet<string> KnownTypes =
        new HashSet<string> { "direct", "paraphrase", "multi-doc", "overlap", "unanswerable", "near-duplicate", "synonym", "keyword", "multi-hop" };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static EvalSet Load(string path) =>
        JsonSerializer.Deserialize<EvalSet>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException($"Could not read question set: {path}");

    /// <summary>
    /// Integrity check: every label must point at something real. A typo in an evidence phrase would otherwise show up
    /// as a "retrieval miss" and send you debugging the wrong thing. Returns problems; empty means valid.
    /// </summary>
    public IReadOnlyList<string> Validate(string documentsRoot)
    {
        var problems = new List<string>();
        var documents = new Dictionary<string, (string Text, HashSet<string> Headings)>(StringComparer.Ordinal);

        (string Text, HashSet<string> Headings)? Doc(string name)
        {
            if (documents.TryGetValue(name, out var cached)) return cached;
            var path = Path.Combine(documentsRoot, name);
            if (!File.Exists(path)) return null;
            var raw = File.ReadAllText(path);
            var headings = Regex.Matches(raw, @"^#{1,6}\s+(.+?)\s*#*\s*$", RegexOptions.Multiline)
                .Select(m => TextNorm.Normalize(m.Groups[1].Value)).ToHashSet();
            return documents[name] = (TextNorm.Normalize(raw), headings);
        }

        foreach (var dup in Questions.GroupBy(q => q.Id).Where(g => g.Count() > 1))
            problems.Add($"Duplicate question id {dup.Key}");

        foreach (var q in Questions)
        {
            if (string.IsNullOrWhiteSpace(q.Question)) problems.Add($"{q.Id}: empty question text");
            if (!KnownTypes.Contains(q.Type)) problems.Add($"{q.Id}: unknown type '{q.Type}'");
            if (q.Type == "unanswerable" && q.Answerable) problems.Add($"{q.Id}: unanswerable question has expected evidence");
            if (q.Type != "unanswerable" && !q.Answerable) problems.Add($"{q.Id}: answerable question has no expected evidence");
            if (q.Type is "multi-doc" or "multi-hop" && q.Requirements.Count < 2) problems.Add($"{q.Id}: {q.Type} question needs at least two requirements");

            foreach (var alt in q.Requirements.SelectMany(r => r.Alternatives()))
            {
                if (Doc(alt.Document) is not { } doc) { problems.Add($"{q.Id}: document not found: {alt.Document}"); continue; }
                if (!doc.Text.Contains(TextNorm.Normalize(alt.Evidence))) problems.Add($"{q.Id}: evidence not found in {alt.Document}: \"{alt.Evidence}\"");
                if (!doc.Headings.Contains(TextNorm.Normalize(alt.Section))) problems.Add($"{q.Id}: section is not a heading in {alt.Document}: \"{alt.Section}\"");
            }
        }
        return problems;
    }
}

public static partial class TextNorm
{
    /// <summary>Lower-case, collapse whitespace, drop Markdown emphasis, so evidence matches regardless of formatting or chunk joins.</summary>
    public static string Normalize(string s) =>
        Whitespace().Replace(s.Replace("**", "").Replace("`", "").ToLowerInvariant(), " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
