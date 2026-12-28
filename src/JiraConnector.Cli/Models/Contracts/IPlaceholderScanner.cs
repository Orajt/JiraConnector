using JiraConnector.Cli.Models.Export;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Scans refined Markdown files for unresolved PII/anonymization placeholders
/// (e.g. [PESEL], [Użytkownik_1], [PERSON], [Pominięto załącznik: ...]) before publishing to Jira.
/// </summary>
public interface IPlaceholderScanner
{
    IReadOnlyList<PlaceholderViolation> ScanText(string markdownContent, string filePath);
}
