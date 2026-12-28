namespace JiraConnector.Cli.Models.Jira;

public sealed class JiraRemoteLinkModel
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public required string Url { get; init; }
    public string? Relationship { get; init; }
    public string? ApplicationType { get; init; }
}
