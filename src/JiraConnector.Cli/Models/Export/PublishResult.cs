namespace JiraConnector.Cli.Models.Export;

public sealed class PublishResult
{
    public required string JiraKey { get; init; }
    public required string SourceFilePath { get; init; }
    public bool IsDryRun { get; init; }
    public bool Succeeded { get; init; }
    public string? ConvertedWikiMarkup { get; init; }
    public string? ArchivedPath { get; init; }
    public List<PlaceholderViolation> Violations { get; init; } = [];
    public string? ErrorMessage { get; init; }
}
