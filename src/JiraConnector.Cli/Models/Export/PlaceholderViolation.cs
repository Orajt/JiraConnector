namespace JiraConnector.Cli.Models.Export;

/// <summary>
/// Represents an unresolved placeholder found by PlaceholderScanner before publishing to Jira.
/// </summary>
public sealed record PlaceholderViolation(
    string FilePath,
    int LineNumber,
    string PlaceholderToken);
