using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;

namespace JiraConnector.Cli.Export;

/// <summary>
/// Scans Markdown content before publishing to Jira for unresolved anonymization,
/// Confluence scope, attachment skip, or refinement placeholders.
/// </summary>
public sealed partial class PlaceholderScanner : IPlaceholderScanner
{
    public IReadOnlyList<PlaceholderViolation> ScanText(string markdownContent, string filePath)
    {
        if (string.IsNullOrEmpty(markdownContent))
        {
            return [];
        }

        var safePath = filePath ?? string.Empty;
        var violations = new List<PlaceholderViolation>();
        var lineNumber = 0;

        using var reader = new StringReader(markdownContent);
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            foreach (Match match in UnresolvedPlaceholderRegex().Matches(line))
            {
                violations.Add(new PlaceholderViolation(safePath, lineNumber, match.Value));
            }
        }

        return violations;
    }

    [GeneratedRegex(
        @"\[(?:Użytkownik_\d+|PL_PESEL|PESEL|NIP|REGON|IBAN|NRB|PL_ID_CARD|DOWOD_OSOBISTY|DOWOD|ADRES|ADDRESS|TELEFON|PHONE|EMAIL|PERSON|LOCATION|NRP|Pominięto załącznik:[^\]]*|Link poza zakresem eksportu[^\]]*|TODO(?::[^\]]*)?|TBD(?::[^\]]*)?)\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnresolvedPlaceholderRegex();
}
