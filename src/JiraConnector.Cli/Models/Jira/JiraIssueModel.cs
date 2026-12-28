namespace JiraConnector.Cli.Models.Jira;

public sealed class JiraIssueModel
{
    public required string Key { get; init; }
    public string Id { get; init; } = string.Empty;
    public required string Summary { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? AcceptanceCriteria { get; set; }
    public string Status { get; init; } = string.Empty;
    public string IssueType { get; init; } = string.Empty;
    public string Priority { get; init; } = string.Empty;
    public string Reporter { get; set; } = string.Empty;
    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? Updated { get; init; }
    public List<JiraCommentModel> Comments { get; init; } = [];
    public List<JiraAttachmentModel> Attachments { get; init; } = [];
    public List<JiraRemoteLinkModel> RemoteLinks { get; init; } = [];
}
