using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WarehouseAssistant.Domain;

namespace WarehouseAssistant.Application.Chunking;

/// <summary>
/// Structure-aware Markdown chunker. Pure and deterministic: same input => same chunks, ids and hashes.
///
/// Strategy:
///  1. Split on headings. A chunk NEVER spans two sections, so "Receiving" and "Damaged goods" text cannot blend into one vector.
///  2. Every chunk carries its heading breadcrumb ("Title > Section > Sub"), which is prepended to the text that gets embedded.
///  3. Within a section, pack whole paragraphs (blank-line separated blocks; lists and tables stay intact) up to the token budget.
///  4. Overlap is applied only when a section must be split, so continuity is kept where text was actually cut.
///  5. A block bigger than the budget falls back to lines, then sentences, then words, then raw characters.
///
/// Tokens are estimated as chars/4. That is crude (a real tokenizer would be exact), but it is deterministic,
/// dependency-free, and good enough for English prose when the budget is a soft target rather than a hard model limit.
/// </summary>
public static class MarkdownChunker
{
    private static readonly Regex HeadingRegex = new(@"^(#{1,6})\s+(.+?)\s*#*\s*$", RegexOptions.Compiled);
    private static readonly Regex SentenceBoundary = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);
    private const string HeadingSeparator = " > ";

    public static int EstimateTokens(string text) => (text.Length + 3) / 4;

    private sealed record Section(IReadOnlyList<string> Segments, string Body);

    /// <param name="mergeSmallSections">
    /// false: one chunk per section at most (a chunk never spans sections).
    /// true: neighbouring small sections under the same parent are packed together until the budget is full. The chunk's
    /// breadcrumb is the shared parent, and each member's own title is kept in the text so no section name is lost.
    /// Trade-off: fewer tiny chunks and a meaningful size knob, versus slightly less topical focus per vector.
    /// </param>
    public static IReadOnlyList<Chunk> Chunk(string documentPath, string markdown, int maxTokens, int overlapPercent,
        bool mergeSmallSections = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTokens, 20);
        ArgumentOutOfRangeException.ThrowIfNegative(overlapPercent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(overlapPercent, 50);

        var path = documentPath.Replace('\\', '/');
        var fallbackTitle = Path.GetFileNameWithoutExtension(path);
        var overlapTokens = maxTokens * overlapPercent / 100;
        var chunks = new List<Chunk>();

        var sections = ParseSections(markdown.Replace("\r\n", "\n"), fallbackTitle).ToList();
        var groups = mergeSmallSections
            ? MergeSections(sections, maxTokens)
            : sections.Select(s => (HeadingPath: string.Join(HeadingSeparator, s.Segments), s.Body)).ToList();

        foreach (var (headingPath, body) in groups)
        {
            // The heading breadcrumb is part of the embedded text, so it consumes budget too.
            var budget = Math.Max(maxTokens - EstimateTokens(headingPath) - 2, maxTokens / 2);
            foreach (var text in PackSection(body, budget, overlapTokens))
            {
                var index = chunks.Count;
                var embeddingText = $"{headingPath}\n\n{text}";
                chunks.Add(new Chunk(DeterministicId(path, index), path, index, headingPath, text, Hash(embeddingText)));
            }
        }
        return chunks;
    }

    // ---- sections -------------------------------------------------------------------------------------------

    private static List<(string HeadingPath, string Body)> MergeSections(List<Section> sections, int maxTokens)
    {
        var result = new List<(string, string)>();
        var members = new List<Section>();

        void Flush()
        {
            if (members.Count > 0) result.Add(Combine(members));
            members.Clear();
        }

        foreach (var s in sections)
        {
            if (members.Count > 0)
            {
                var (path, body) = Combine([.. members, s]);
                if (IsRelated(members[0], s) && EstimateTokens(path) + EstimateTokens(body) + 2 <= maxTokens)
                {
                    members.Add(s);
                    continue;
                }
                Flush();
            }
            members.Add(s);
        }
        Flush();
        return result;
    }

    /// <summary>Same parent as the group's first section, or a child of it. Never climbs out of the first section's subtree.</summary>
    private static bool IsRelated(Section first, Section next)
    {
        var parent = next.Segments.Take(next.Segments.Count - 1);
        return parent.SequenceEqual(first.Segments.Take(first.Segments.Count - 1)) || parent.SequenceEqual(first.Segments);
    }

    private static (string HeadingPath, string Body) Combine(IReadOnlyList<Section> members)
    {
        if (members.Count == 1) return (string.Join(HeadingSeparator, members[0].Segments), members[0].Body);

        var prefix = members[0].Segments.ToList();
        foreach (var m in members.Skip(1))
        {
            var common = 0;
            while (common < prefix.Count && common < m.Segments.Count && prefix[common] == m.Segments[common]) common++;
            prefix = prefix.Take(common).ToList();
        }

        var parts = members.Select(m =>
        {
            var title = string.Join(HeadingSeparator, m.Segments.Skip(prefix.Count));
            return title.Length == 0 ? m.Body : $"**{title}**\n{m.Body}";
        });
        return (string.Join(HeadingSeparator, prefix), string.Join("\n\n", parts));
    }

    private static IEnumerable<Section> ParseSections(string markdown, string fallbackTitle)
    {
        var stack = new List<(int Level, string Title)>();
        var body = new StringBuilder();
        var inFence = false;

        IReadOnlyList<string> CurrentPath() => stack.Count == 0 ? [fallbackTitle] : stack.Select(s => s.Title).ToList();

        foreach (var line in markdown.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;

            var m = inFence ? Match.Empty : HeadingRegex.Match(line);
            if (!m.Success)
            {
                body.Append(line).Append('\n');
                continue;
            }

            var text = body.ToString().Trim();
            if (text.Length > 0) yield return new Section(CurrentPath(), text);
            body.Clear();

            var level = m.Groups[1].Length;
            stack.RemoveAll(s => s.Level >= level);
            stack.Add((level, m.Groups[2].Value.Trim()));
        }

        var last = body.ToString().Trim();
        if (last.Length > 0) yield return new Section(CurrentPath(), last);
    }

    // ---- packing --------------------------------------------------------------------------------------------

    private static IEnumerable<string> PackSection(string body, int budget, int overlapTokens)
    {
        var pieces = Regex.Split(body, @"\n\s*\n")
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .SelectMany(p => SplitOversized(p, budget, level: 0));

        var current = new StringBuilder();
        foreach (var piece in pieces)
        {
            if (current.Length == 0) { current.Append(piece); continue; }

            if (EstimateTokens(current.ToString()) + EstimateTokens(piece) + 1 <= budget)
            {
                current.Append("\n\n").Append(piece);
                continue;
            }

            var emitted = current.ToString();
            yield return emitted;

            // Carry a tail of the previous chunk forward, but never so much that the new chunk overflows.
            var tailTokens = Math.Min(overlapTokens, budget - EstimateTokens(piece) - 1);
            var tail = tailTokens > 0 ? Tail(emitted, tailTokens) : "";
            current.Clear();
            if (tail.Length > 0) current.Append(tail).Append("\n\n");
            current.Append(piece);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string Tail(string text, int tokens)
    {
        var chars = tokens * 4;
        if (text.Length <= chars) return text;
        var start = text.Length - chars;
        var boundary = text.IndexOfAny([' ', '\n'], start);   // snap forward to a word boundary
        return boundary < 0 ? "" : text[(boundary + 1)..].TrimStart();
    }

    /// <summary>Splits text that exceeds the budget: lines -> sentences -> words -> raw characters.</summary>
    private static IEnumerable<string> SplitOversized(string text, int budget, int level)
    {
        if (EstimateTokens(text) <= budget) { yield return text; yield break; }

        if (level > 2)
        {
            var size = budget * 4;
            for (var i = 0; i < text.Length; i += size) yield return text.Substring(i, Math.Min(size, text.Length - i));
            yield break;
        }

        var (units, joiner) = level switch
        {
            0 => (text.Split('\n'), "\n"),
            1 => (SentenceBoundary.Split(text), " "),
            _ => (text.Split(' ', StringSplitOptions.RemoveEmptyEntries), " "),
        };

        if (units.Length <= 1)
        {
            foreach (var p in SplitOversized(text, budget, level + 1)) yield return p;
            yield break;
        }

        var current = new StringBuilder();
        foreach (var unit in units)
        foreach (var part in SplitOversized(unit, budget, level + 1))
        {
            if (current.Length == 0) current.Append(part);
            else if (EstimateTokens(current.ToString()) + EstimateTokens(part) + 1 <= budget) current.Append(joiner).Append(part);
            else { yield return current.ToString(); current.Clear().Append(part); }
        }
        if (current.Length > 0) yield return current.ToString();
    }

    // ---- identity -------------------------------------------------------------------------------------------

    /// <summary>Stable across runs and machines: re-ingesting the same document upserts the same point ids.</summary>
    private static Guid DeterministicId(string path, int index) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}#{index}")).AsSpan(0, 16));

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
