namespace JiraConnector.Cli.Models.Jira;

public sealed class JiraCommentModel
{
    public string Id { get; init; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? Updated { get; init; }
}
