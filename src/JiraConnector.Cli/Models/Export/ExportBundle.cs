using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Jira;

namespace JiraConnector.Cli.Models.Export;

/// <summary>
/// Complete sanitized refinement bundle ready for export to output/YYYY-MM-DD/.
/// </summary>
public sealed class ExportBundle
{
    public DateOnly BundleDate { get; init; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public string ExecutedJql { get; init; } = string.Empty;
    public List<JiraIssueModel> JiraIssues { get; init; } = [];
    public ConfluenceFetchResult Confluence { get; init; } = new();
    public List<RedactedImageResult> RedactedImages { get; init; } = [];
    public List<QuarantinedAttachmentResult> QuarantinedAttachments { get; init; } = [];
    public RedactionSummary RedactionSummary { get; init; } = new();
}
