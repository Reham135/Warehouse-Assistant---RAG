using System.Text.RegularExpressions;
using WarehouseAssistant.Application.Privacy;

namespace WarehouseAssistant.Infrastructure.Privacy;

/// <summary>
/// Pattern-based PII redaction. Deliberately simple and honest about what it is.
///
/// CATCHES (structured identifiers): email addresses, phone numbers (international, separated local, Egyptian mobile),
/// IBANs (mod-97 checked), payment card numbers (Luhn checked), Egyptian 14-digit national IDs (structure checked),
/// US SSNs, IPv4 addresses.
///
/// DOES NOT CATCH: personal names, postal addresses, free-text descriptions of a person ("the driver with the red
/// beard"), dates of birth, employee ids and customer account numbers in company-specific formats, anything in a
/// language/format not listed above, and anything deliberately obfuscated ("john at example dot com").
/// Detecting those needs context, which is what an NER model is for. This class is the cheap, deterministic floor,
/// not a compliance guarantee.
///
/// KNOWN FALSE POSITIVES: long numeric barcodes (GTIN-14, SSCC) can pass the Luhn check by chance and be redacted as
/// card numbers; four-part version numbers (1.2.3.4) look like IPv4 addresses. Over-redaction is the safer failure.
///
/// Placeholders are consistent within one call: the same value gets the same placeholder ([EMAIL_1] twice), and the
/// same number written in two formats is treated as one value. Originals are not kept and cannot be restored.
/// Order matters: more specific patterns run first so a national ID is not mislabelled as a phone number.
/// </summary>
public sealed partial class RegexPiiRedactor : IPiiRedactor
{
    private static readonly IReadOnlyDictionary<string, int> NoFindings = new Dictionary<string, int>();

    public RedactionResult Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return new RedactionResult(text, NoFindings);

        var counts = new Dictionary<string, int>();
        var placeholders = new Dictionary<(string Type, string Value), string>();
        var nextNumber = new Dictionary<string, int>();

        string Apply(string input, Regex pattern, string type, Func<string, bool>? isValid = null) =>
            pattern.Replace(input, m =>
            {
                if (isValid is not null && !isValid(m.Value)) return m.Value;

                var key = (type, Canonical(m.Value));
                if (!placeholders.TryGetValue(key, out var placeholder))
                {
                    nextNumber[type] = nextNumber.GetValueOrDefault(type) + 1;
                    placeholder = $"[{type}_{nextNumber[type]}]";
                    placeholders[key] = placeholder;
                }
                counts[type] = counts.GetValueOrDefault(type) + 1;
                return placeholder;
            });

        var t = text;
        t = Apply(t, Email(), "EMAIL");
        t = Apply(t, Iban(), "IBAN", IsValidIban);
        t = Apply(t, EgyptianNationalId(), "NATIONAL_ID", IsValidEgyptianNationalId);
        t = Apply(t, UsSsn(), "SSN", IsValidSsn);
        t = Apply(t, Card(), "CARD", IsValidCard);
        t = Apply(t, Ipv4(), "IP");
        t = Apply(t, InternationalPhone(), "PHONE", HasPhoneDigitCount);
        t = Apply(t, SeparatedLocalPhone(), "PHONE", HasPhoneDigitCount);
        t = Apply(t, EgyptianMobile(), "PHONE", HasPhoneDigitCount);

        return new RedactionResult(t, counts.Count == 0 ? NoFindings : counts);
    }

    // ---- patterns -------------------------------------------------------------------------------------------

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?\b")]
    private static partial Regex Iban();

    [GeneratedRegex(@"(?<!\d)[23]\d{13}(?!\d)")]
    private static partial Regex EgyptianNationalId();

    [GeneratedRegex(@"(?<!\d)\d{3}-\d{2}-\d{4}(?!\d)")]
    private static partial Regex UsSsn();

    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){12,18}\d(?!\d)")]
    private static partial Regex Card();

    [GeneratedRegex(@"(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.]\d)")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![\w/])\+\d{1,3}[\s.-]?(?:\(\d{1,4}\)[\s.-]?)?\d{2,4}(?:[\s.-]?\d{2,4}){1,4}(?!\w)")]
    private static partial Regex InternationalPhone();

    [GeneratedRegex(@"(?<![\w/.])(?:\(\d{2,4}\)[\s.-]?|\d{2,4}[\s.-])\d{3,4}[\s.-]\d{3,4}(?![\w.]?\d)")]
    private static partial Regex SeparatedLocalPhone();

    [GeneratedRegex(@"(?<!\d)01[0125]\d{8}(?!\d)")]
    private static partial Regex EgyptianMobile();

    // ---- validators: cut false positives from the broad patterns --------------------------------------------

    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    /// <summary>Same value in different formatting maps to one placeholder.</summary>
    private static string Canonical(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool HasPhoneDigitCount(string s) => Digits(s).Length is >= 9 and <= 15;

    private static bool IsValidCard(string s)
    {
        var digits = Digits(s);
        if (digits.Length is < 13 or > 19) return false;
        var sum = 0;
        var alternate = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alternate) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            alternate = !alternate;
        }
        return sum % 10 == 0;
    }

    private static bool IsValidIban(string s)
    {
        var iban = s.Replace(" ", "");
        if (iban.Length is < 15 or > 34) return false;
        var rearranged = iban[4..] + iban[..4];
        var remainder = 0;
        foreach (var c in rearranged)
        {
            var value = char.IsDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = (value < 10 ? remainder * 10 + value : remainder * 100 + value) % 97;
        }
        return remainder == 1;
    }

    /// <summary>century(1) YYMMDD(6) governorate(2) sequence(4) check(1).</summary>
    private static bool IsValidEgyptianNationalId(string s)
    {
        var month = int.Parse(s.AsSpan(3, 2));
        var day = int.Parse(s.AsSpan(5, 2));
        var governorate = int.Parse(s.AsSpan(7, 2));
        return month is >= 1 and <= 12 && day is >= 1 and <= 31 && (governorate is >= 1 and <= 35 || governorate == 88);
    }

    private static bool IsValidSsn(string s)
    {
        var area = int.Parse(s.AsSpan(0, 3));
        var group = int.Parse(s.AsSpan(4, 2));
        var serial = int.Parse(s.AsSpan(7, 4));
        return area is not (0 or 666) && area < 900 && group != 0 && serial != 0;
    }
}
