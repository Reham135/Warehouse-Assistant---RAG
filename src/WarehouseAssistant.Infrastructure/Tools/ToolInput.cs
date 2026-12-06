using System.Text.RegularExpressions;

namespace WarehouseAssistant.Infrastructure.Tools;

/// <summary>What a tool returns when the model's arguments are unusable. The model can read this and correct itself.</summary>
public sealed record ToolError(string Error, string Hint);

/// <summary>
/// Validation and normalisation of everything the model passes to a tool. The model is an untrusted caller: it can pass
/// anything, including text copied from a user who is trying to break things. Every value is checked against a strict
/// shape BEFORE it gets near SQL, and SQL itself only ever receives parameters (never concatenated text).
/// Each method returns the cleaned value, or null plus an error message.
/// </summary>
public static partial class ToolInput
{
    public const int DefaultMax = 10;
    public const int HardMax = 25;
    public const int MaxTextLength = 50;

    public static readonly IReadOnlyList<string> OrderStatuses = ["Picking", "Packed", "Shipped", "Delivered", "Short"];
    public static readonly IReadOnlyList<string> InboundStatuses = ["Scheduled", "Arrived", "Receiving", "Received", "Rejected"];
    public static readonly IReadOnlyList<string> ReturnStatuses = ["Authorised", "Received", "Inspected", "Credited", "Refused"];
    public static readonly IReadOnlyList<string> ReturnReasons = ["WRONG", "DEFECT", "TRANSIT", "OVER"];
    public static readonly IReadOnlyList<string> SupplierStatuses = ["Approved", "OnPlan", "Restricted"];

    // [0-9], never \d: in .NET \d matches every Unicode digit (full-width, Arabic-Indic, ...), which a strict code format must not accept.
    // \z, never $: in .NET $ also matches just before a trailing newline.
    [GeneratedRegex(@"^SKU-[0-9]{3,6}\z")] private static partial Regex SkuPattern();
    [GeneratedRegex(@"^ORD-[0-9]{4,8}\z")] private static partial Regex OrderPattern();
    [GeneratedRegex(@"^RMA-[0-9]{3,6}\z")] private static partial Regex RmaPattern();
    [GeneratedRegex(@"^[RD][0-9]{1,2}\z")] private static partial Regex DockPattern();

    public static string? Sku(string? value, out ToolError? error) =>
        Code(value, SkuPattern(), "sku", "SKU-1042", out error);

    public static string? OrderNumber(string? value, out ToolError? error) =>
        Code(value, OrderPattern(), "orderNumber", "ORD-100245", out error);

    public static string? Rma(string? value, out ToolError? error) =>
        Code(value, RmaPattern(), "rma", "RMA-7005", out error);

    /// <summary>Optional. Null or blank means "no filter".</summary>
    public static string? DockDoor(string? value, out ToolError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Code(value, DockPattern(), "dockDoor", "R4", out error);
    }

    /// <summary>Optional enum filter, matched case-insensitively and returned in its canonical spelling.</summary>
    public static string? OneOf(string? value, IReadOnlyList<string> allowed, string parameter, out ToolError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            error = new ToolError($"'{Trim(value)}' is not a valid {parameter}.", $"Use one of: {string.Join(", ", allowed)}.");
        return match;
    }

    /// <summary>Optional grade filter: A, B or C.</summary>
    public static string? Grade(string? value, out ToolError? error) => OneOf(value, ["A", "B", "C"], "grade", out error);

    /// <summary>
    /// Free text used in a LIKE search. Returned already wrapped as a '%text%' pattern with LIKE wildcards neutralised, so
    /// a search for "%" matches a literal percent sign instead of everything. Use with ESCAPE '\'.
    /// </summary>
    public static string? SearchPattern(string? value, string parameter, bool required, out ToolError? error)
    {
        error = null;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            if (required) error = new ToolError($"{parameter} is required.", $"Give a short word or phrase, up to {MaxTextLength} characters.");
            return null;
        }
        if (text.Length > MaxTextLength)
        {
            error = new ToolError($"{parameter} is too long ({text.Length} characters).", $"Use at most {MaxTextLength} characters.");
            return null;
        }
        if (text.Any(char.IsControl))
        {
            error = new ToolError($"{parameter} contains control characters.", "Use plain text.");
            return null;
        }
        // Backslash first (it is the escape character), then the three characters LIKE treats as wildcards: % _ [
        var escaped = text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");
        return "%" + escaped + "%";
    }

    /// <summary>Row limit: defaults to 10, never below 1, never above 25, whatever the model asks for.</summary>
    public static int Max(int? requested) => Math.Clamp(requested ?? DefaultMax, 1, HardMax);

    private static string? Code(string? value, Regex pattern, string parameter, string example, out ToolError? error)
    {
        error = null;
        var cleaned = value?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(cleaned) || !pattern.IsMatch(cleaned))
        {
            error = new ToolError($"'{Trim(value)}' is not a valid {parameter}.", $"Expected a code like {example}.");
            return null;
        }
        return cleaned;
    }

    // Echoing the bad value back is useful to the model, but it is attacker-controlled text: cap its length and strip anything odd.
    private static string Trim(string? value)
    {
        var v = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray());
        return v.Length > 40 ? v[..40] + "..." : v;
    }
}
