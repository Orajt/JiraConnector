namespace JiraConnector.Cli.Models.Confluence;

public sealed class ConfluenceCommentModel
{
    public string Id { get; init; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string MarkdownBody { get; set; } = string.Empty;
    public DateTimeOffset? Created { get; init; }
}
