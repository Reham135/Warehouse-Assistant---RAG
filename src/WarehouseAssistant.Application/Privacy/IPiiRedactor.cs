namespace WarehouseAssistant.Application.Privacy;

/// <param name="Text">The text with each detected item replaced by a placeholder such as [EMAIL_1].</param>
/// <param name="Counts">Occurrences replaced, by type. Never contains the original values.</param>
public sealed record RedactionResult(string Text, IReadOnlyDictionary<string, int> Counts)
{
    public int Total => Counts.Values.Sum();
}

/// <summary>
/// Removes anything that looks like personal data from text before it leaves the process.
/// An interface because there is a plausible second implementation (e.g. an NER-based service such as Presidio).
/// </summary>
public interface IPiiRedactor
{
    RedactionResult Redact(string text);
}
