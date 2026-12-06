using System.Text.RegularExpressions;

namespace WarehouseAssistant.Application.Answering;

/// <summary>
/// Maps the model's [n] markers back to the excerpts we actually supplied.
/// Models drift: "[1, 2]", "[3]" when only two excerpts exist, or no markers at all. We normalise the first,
/// drop the second, and surface the third as a warning rather than silently presenting an uncited answer as sourced.
/// </summary>
public static partial class CitationParser
{
    public sealed record Parsed(string Text, IReadOnlyList<int> Numbers);

    public static Parsed Parse(string answer, int excerptCount)
    {
        var order = new List<int>();

        var cleaned = Marker().Replace(answer, m =>
        {
            var valid = m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var n) ? n : -1)
                .Where(n => n >= 1 && n <= excerptCount)
                .Distinct()
                .ToList();
            foreach (var n in valid.Where(n => !order.Contains(n))) order.Add(n);
            return string.Concat(valid.Select(n => $"[{n}]"));
        });

        return new Parsed(Spacing().Replace(cleaned, " ").Trim(), order);
    }

    [GeneratedRegex(@"\[\s*(\d+(?:\s*,\s*\d+)*)\s*\]")]
    private static partial Regex Marker();

    // Removing an invalid marker can leave a double space or a space before punctuation.
    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex Spacing();
}
