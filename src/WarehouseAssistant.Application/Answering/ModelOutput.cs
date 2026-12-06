using System.Text.RegularExpressions;

namespace WarehouseAssistant.Application.Answering;

/// <summary>
/// Cleans text a model produced before a person sees it.
///
/// Some models put their chain of thought inline, in the answer text, inside tags: Gemma writes
/// <c>&lt;thought&gt;…&lt;/thought&gt;</c> (sometimes malformed, e.g. <c>&lt;thought&gt;thought&gt;</c>), others
/// <c>&lt;think&gt;…&lt;/think&gt;</c>. Showing it is not just untidy: a real probe found those blocks quoting the system prompt and
/// listing the tool names. So this is a security control, and it fails CLOSED:
///  - balanced blocks are removed;
///  - an opening tag with no matching close means "everything after this is reasoning", so it is cut off to the end rather than
///    risk leaking it (the answer may then be empty, and callers must treat an empty result as a failure);
///  - stray closing tags are removed.
/// </summary>
public static partial class ModelOutput
{
    [GeneratedRegex(@"<(?:thought|think|thinking)\b[^>]*>.*?</(?:thought|think|thinking)\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Balanced();

    [GeneratedRegex(@"<(?:thought|think|thinking)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Opening();

    [GeneratedRegex(@"</(?:thought|think|thinking)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex Closing();

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var t = Balanced().Replace(text, "");

        var unmatched = Opening().Match(t);
        if (unmatched.Success) t = t[..unmatched.Index];

        return Closing().Replace(t, "").Trim();
    }

    /// <summary>True if the raw text contained reasoning markup (useful to record that a model leaked).</summary>
    public static bool ContainsReasoning(string? text) =>
        !string.IsNullOrEmpty(text) && (Opening().IsMatch(text) || Closing().IsMatch(text));
}
