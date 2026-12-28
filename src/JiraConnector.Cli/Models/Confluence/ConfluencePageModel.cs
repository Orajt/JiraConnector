namespace JiraConnector.Cli.Models.Confluence;

public sealed class ConfluencePageModel
{
    public required string PageId { get; init; }
    public string SpaceKey { get; init; } = string.Empty;
    public required string Title { get; set; }
    public required string Slug { get; init; }
    public int Depth { get; init; } // 1 = L1 (from Jira), 2 = L2 (linked from L1)
    public string SourceUrl { get; init; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset? LastUpdated { get; init; }
    public string MarkdownBody { get; set; } = string.Empty;
    public List<string> LinkedFromJiraKeys { get; init; } = [];
    public List<string> LinkedPageIds { get; init; } = [];
    public List<ConfluenceCommentModel> Comments { get; init; } = [];
    public List<ConfluenceAttachmentModel> Attachments { get; init; } = [];
}
