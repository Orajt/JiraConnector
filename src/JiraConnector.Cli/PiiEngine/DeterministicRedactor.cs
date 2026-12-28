using System.Text;
using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Anonymization;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// Layer 2 deterministic PII redactor using compiled [GeneratedRegex] patterns and checksum validation.
/// CRITICAL SECURITY RULE (RODO): This layer NEVER consults allowlist.yaml and cannot be disabled by it.
/// Both text anonymization and OCR image redaction use DetectSpans(string) as the Single Source of Truth.
/// Raw matched values are NEVER stored in RedactionRecord or logged.
/// </summary>
public sealed partial class DeterministicRedactor
{
    private static readonly int[] PeselWeights = [1, 3, 7, 9, 1, 3, 7, 9, 1, 3];
    private static readonly int[] NipWeights = [6, 5, 7, 2, 3, 4, 5, 6, 7];
    private static readonly int[] Regon9Weights = [8, 9, 2, 3, 4, 5, 6, 7];
    private static readonly int[] Regon14Weights = [2, 4, 8, 5, 0, 9, 7, 3, 6, 1, 2, 4, 8];
    private static readonly int[] IdCardWeights = [7, 3, 1, 9, 7, 3, 1, 7, 3];

    /// <summary>
    /// Detects all non-overlapping deterministic Layer 2 PII spans with offsets referencing the original text.
    /// Priority order (longest/most-specific first) ensures spans like full Polish IBAN or postal addresses
    /// are never torn apart by shorter rules.
    /// </summary>
    public IReadOnlyList<PiiSpan> DetectSpans(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var accepted = new List<PiiSpan>();

        CollectNonOverlapping(text, PolishIbanOrNrbRegex(), IsValidPolishIbanOrNrb, "IBAN", "[IBAN]", accepted);
        CollectNonOverlapping(text, EmailRegex(), static _ => true, "EMAIL", "[EMAIL]", accepted);
        CollectNonOverlapping(text, PolishAddressRegex(), static _ => true, "ADDRESS", "[ADRES]", accepted);
        CollectNonOverlapping(text, PeselRegex(), IsValidPesel, "PESEL", "[PESEL]", accepted);
        CollectNonOverlapping(text, Regon14Regex(), IsValidRegon, "REGON", "[REGON]", accepted);
        CollectNonOverlapping(text, Regon9Regex(), IsValidRegon, "REGON", "[REGON]", accepted);
        CollectNonOverlapping(text, NipRegex(), IsValidNip, "NIP", "[NIP]", accepted);
        // Per specification: match [A-Z]{3}\s?\d{6} with word boundaries so synthetic mock IDs like "ABC 123456" are also redacted.
        CollectNonOverlapping(text, PolishIdCardRegex(), static _ => true, "PL_ID_CARD", "[DOWOD_OSOBISTY]", accepted);
        CollectNonOverlapping(text, PhoneRegex(), IsValidPhoneCandidate, "PHONE", "[TELEFON]", accepted);

        accepted.Sort((a, b) => a.Start.CompareTo(b.Start));
        return accepted;
    }

    public string Redact(string text, string sourceId, string fieldName, RedactionSummary summary)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        ArgumentNullException.ThrowIfNull(summary);

        var spans = DetectSpans(text);
        if (spans.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text);
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            var span = spans[i];
            sb.Remove(span.Start, span.End - span.Start);
            sb.Insert(span.Start, span.Replacement);
            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer2Deterministic,
                span.EntityType,
                sourceId,
                fieldName,
                Score: span.Score));
        }

        return sb.ToString();
    }

    public static bool IsValidPesel(string candidate)
    {
        Span<int> digits = stackalloc int[11];
        if (!TryExtractExactDigits(candidate, digits))
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < PeselWeights.Length; i++)
        {
            sum += digits[i] * PeselWeights[i];
        }

        var checkDigit = (10 - (sum % 10)) % 10;
        if (checkDigit != digits[10])
        {
            return false;
        }

        var yy = (digits[0] * 10) + digits[1];
        var rawMonth = (digits[2] * 10) + digits[3];
        var day = (digits[4] * 10) + digits[5];

        int year;
        int month;
        if (rawMonth is >= 1 and <= 12)
        {
            year = 1900 + yy;
            month = rawMonth;
        }
        else if (rawMonth is >= 21 and <= 32)
        {
            year = 2000 + yy;
            month = rawMonth - 20;
        }
        else if (rawMonth is >= 41 and <= 52)
        {
            year = 2100 + yy;
            month = rawMonth - 40;
        }
        else if (rawMonth is >= 61 and <= 72)
        {
            year = 2200 + yy;
            month = rawMonth - 60;
        }
        else if (rawMonth is >= 81 and <= 92)
        {
            year = 1800 + yy;
            month = rawMonth - 80;
        }
        else
        {
            return false;
        }

        return day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    public static bool IsValidNip(string candidate)
    {
        var cleaned = StripPrefixAndSeparators(candidate, stripPlPrefix: true);
        Span<int> digits = stackalloc int[10];
        if (!TryExtractExactDigits(cleaned, digits))
        {
            return false;
        }

        if (AllZero(digits))
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < NipWeights.Length; i++)
        {
            sum += digits[i] * NipWeights[i];
        }

        var mod = sum % 11;
        return mod != 10 && mod == digits[9];
    }

    public static bool IsValidRegon(string candidate)
    {
        var cleaned = StripPrefixAndSeparators(candidate, stripPlPrefix: false);
        if (cleaned.Length == 9)
        {
            Span<int> digits = stackalloc int[9];
            if (!TryExtractExactDigits(cleaned, digits) || AllZero(digits))
            {
                return false;
            }

            return CheckRegon9(digits);
        }

        if (cleaned.Length == 14)
        {
            Span<int> digits = stackalloc int[14];
            if (!TryExtractExactDigits(cleaned, digits) || AllZero(digits))
            {
                return false;
            }

            if (!CheckRegon9(digits[..9]))
            {
                return false;
            }

            var sum = 0;
            for (var i = 0; i < Regon14Weights.Length; i++)
            {
                sum += digits[i] * Regon14Weights[i];
            }

            var mod = sum % 11;
            var expected = mod == 10 ? 0 : mod;
            return expected == digits[13];
        }

        return false;
    }

    public static bool IsValidPolishIbanOrNrb(string candidate)
    {
        var normalized = NormalizeAlphanumericUpper(candidate);
        if (normalized.Length == 26 && AllAsciiDigits(normalized))
        {
            normalized = "PL" + normalized;
        }

        if (normalized.Length != 28 || !normalized.StartsWith("PL", StringComparison.Ordinal))
        {
            return false;
        }

        if (!AllAsciiDigits(normalized.AsSpan(2)))
        {
            return false;
        }

        // Move first 4 chars ("PL" + check digits) to the end and compute mod 97 == 1.
        var remainder = 0;
        foreach (var ch in normalized.AsSpan(4))
        {
            remainder = AccumulateMod97(remainder, ch);
        }

        foreach (var ch in normalized.AsSpan(0, 4))
        {
            remainder = AccumulateMod97(remainder, ch);
        }

        return remainder == 1;
    }

    /// <summary>
    /// Official checksum validator for Polish ID cards (dowód osobisty).
    /// Note: Layer 2 DetectSpans intentionally matches [A-Z]{3}\s?\d{6} without checksum rejection
    /// so synthetic test IDs (e.g. "ABC 123456") are also redacted.
    /// </summary>
    public static bool IsValidPolishIdCard(string candidate)
    {
        var normalized = NormalizeAlphanumericUpper(candidate);
        if (normalized.Length != 9)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < 3; i++)
        {
            var ch = normalized[i];
            if (ch is < 'A' or > 'Z')
            {
                return false;
            }

            var value = ch - 'A' + 10;
            sum += value * IdCardWeights[i];
        }

        for (var i = 3; i < 9; i++)
        {
            var ch = normalized[i];
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }

            var value = ch - '0';
            sum += value * IdCardWeights[i];
        }

        return sum % 10 == 0;
    }

    private static bool IsValidPhoneCandidate(string candidate)
    {
        var digitCount = 0;
        foreach (var ch in candidate)
        {
            if (char.IsAsciiDigit(ch))
            {
                digitCount++;
            }
        }

        var trimmed = candidate.Trim();
        if (trimmed.StartsWith('+') || trimmed.StartsWith("00", StringComparison.Ordinal))
        {
            return digitCount is >= 9 and <= 15;
        }

        return digitCount == 9;
    }

    private static bool CheckRegon9(ReadOnlySpan<int> digits)
    {
        var sum = 0;
        for (var i = 0; i < Regon9Weights.Length; i++)
        {
            sum += digits[i] * Regon9Weights[i];
        }

        var mod = sum % 11;
        var expected = mod == 10 ? 0 : mod;
        return expected == digits[8];
    }

    private static void CollectNonOverlapping(
        string input,
        Regex regex,
        Func<string, bool> validator,
        string entityType,
        string placeholder,
        List<PiiSpan> accepted)
    {
        foreach (Match match in regex.Matches(input))
        {
            if (!match.Success || match.Length == 0 || !validator(match.Value))
            {
                continue;
            }

            var start = match.Index;
            var end = match.Index + match.Length;
            if (OverlapsAny(start, end, accepted))
            {
                continue;
            }

            accepted.Add(new PiiSpan(
                Start: start,
                End: end,
                Layer: RedactionLayer.Layer2Deterministic,
                EntityType: entityType,
                Replacement: placeholder,
                Score: 1.0));
        }
    }

    private static bool OverlapsAny(int start, int end, List<PiiSpan> accepted)
    {
        foreach (var existing in accepted)
        {
            if (start < existing.End && end > existing.Start)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractExactDigits(ReadOnlySpan<char> input, Span<int> target)
    {
        if (input.Length != target.Length)
        {
            return false;
        }

        for (var i = 0; i < input.Length; i++)
        {
            if (!char.IsAsciiDigit(input[i]))
            {
                return false;
            }

            target[i] = input[i] - '0';
        }

        return true;
    }

    private static bool AllZero(ReadOnlySpan<int> digits)
    {
        foreach (var d in digits)
        {
            if (d != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllAsciiDigits(ReadOnlySpan<char> chars)
    {
        foreach (var ch in chars)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string StripPrefixAndSeparators(string input, bool stripPlPrefix)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is ' ' or '-' or '\u00A0' or '\t')
            {
                continue;
            }

            sb.Append(char.ToUpperInvariant(ch));
        }

        var result = sb.ToString();
        if (stripPlPrefix && result.StartsWith("PL", StringComparison.Ordinal))
        {
            return result[2..];
        }

        return result;
    }

    private static string NormalizeAlphanumericUpper(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is ' ' or '-' or '\u00A0' or '\t')
            {
                continue;
            }

            sb.Append(char.ToUpperInvariant(ch));
        }

        return sb.ToString();
    }

    private static int AccumulateMod97(int current, char ch)
    {
        if (char.IsAsciiDigit(ch))
        {
            return ((current * 10) + (ch - '0')) % 97;
        }

        var value = ch - 'A' + 10; // 10..35 (two decimal digits)
        return ((current * 100) + value) % 97;
    }

    // Polish IBAN (PL + 26 digits) or NRB (26 digits), optional spaces/hyphens in 2 + 6x4 or continuous format.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[Pp][Ll][ \t-]{0,2})?\d{2}(?:[ \t-]{0,2}\d{4}){6}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex PolishIbanOrNrbRegex();

    // Practical email regex (RFC-inspired, allows sentence-ending period while avoiding partial domain matches).
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,24}(?![A-Za-z0-9_%+-]|\.[A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    // Polish postal address: street (with optional prefix ul./al./pl./os.) + number + postal code XX-XXX + city.
    // Never touches currency amounts (e.g. "1 450,00 PLN") or institution names without postal codes (e.g. "Urząd Skarbowy w Olsztynie").
    [GeneratedRegex(
        @"(?:(?:\b(?:ul|al|pl|os|ulica|aleja|plac|osiedle)\.?[ \t]+(?:[A-ZĄĆĘŁŃÓŚŹŻ0-9][a-ząćęłńóśźżA-ZĄĆĘŁŃÓŚŹŻ0-9.-]*[ \t]+){1,4})|(?<![A-Za-zĄĆĘŁŃÓŚŹŻąćęłńóśźż0-9])[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+(?:-[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+)*[ \t]+)\d{1,4}[A-Za-z]?(?:/\d{1,4}[A-Za-z]?)?(?:[ \t]*m\.?[ \t]*\d{1,4})?,?[ \t]+\d{2}-\d{3}[ \t]+[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+(?:-[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+)*",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex PolishAddressRegex();

    // PESEL: exactly 11 digits not embedded in a longer digit run.
    [GeneratedRegex(@"(?<!\d)\d{11}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PeselRegex();

    // REGON-14: exactly 14 digits not embedded in a longer digit run.
    [GeneratedRegex(@"(?<!\d)\d{14}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Regon14Regex();

    // REGON-9: exactly 9 digits not embedded in a longer digit run.
    [GeneratedRegex(@"(?<!\d)\d{9}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Regon9Regex();

    // NIP: optional PL prefix + 10 digits (continuous, 3-3-2-2, or 3-2-2-3 with space/hyphen).
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[Pp][Ll][\s-]?)?(?:\d{3}[\s-]\d{3}[\s-]\d{2}[\s-]\d{2}|\d{3}[\s-]\d{2}[\s-]\d{2}[\s-]\d{3}|\d{10})(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex NipRegex();

    // Polish ID card (dowód osobisty): 3 uppercase letters + optional whitespace/hyphen + 6 digits with strict alphanumeric boundaries.
    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Z]{3}[\s-]?\d{6}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex PolishIdCardRegex();

    // Phone numbers:
    //  1. International with '+' or '00' prefix (e.g. +48 601 202 303, +48501234567, +48 (22) 123-45-67, 0048 123 456 789)
    //  2. Polish formatted 9-digit mobile/landline with separators (501 234 567, 501-234-567, 22 123 45 67, (22) 123-45-67)
    //  3. Bare 9-digit Polish mobile prefix (45, 50, 51, 53, 57, 60, 66, 69, 72, 73, 78, 79, 88) to avoid false-masking
    //     invalid 9-digit REGONs like 123456789
    //  4. Bare 9-digit number immediately following an explicit phone label (tel., telefon, phone, kom., fax)
    [GeneratedRegex(
        @"(?<!\d)(?:(?:\+|00)[1-9]\d{0,2}[\s.-]?(?:\(?\d{2,3}\)?[\s.-]?\d{3}[\s.-]?\d{2}[\s.-]?\d{2}|\d{3}[\s.-]?\d{3}[\s.-]?\d{3}|\d{6,12})|\(\d{2}\)[\s-]?\d{3}[\s-]?\d{2}[\s-]?\d{2}|\d{2}[\s-]\d{3}[\s-]\d{2}[\s-]\d{2}|\d{3}[\s-]\d{3}[\s-]\d{3}|(?:45|50|51|53|57|60|66|69|72|73|78|79|88)\d{7}|(?<=(?:tel|telefon|phone|kom|fax)[\s.:#-]{1,4})\d{9})(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PhoneRegex();
}
