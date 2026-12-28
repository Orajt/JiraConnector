using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Jira;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Confluence client supporting L1/L2 bounded traversal, global pageId deduplication,
/// cycle protection, AllowedSpaces filter, MaxL2PagesPerL1 limit, and XHTML -> Markdown conversion.
/// </summary>
public interface IConfluenceClient
{
    Task<ConfluenceFetchResult> FetchLinkedPagesAsync(
        IReadOnlyList<JiraIssueModel> jiraIssues,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads an image attachment exclusively into memory (RAM).
    /// Implementations MUST NOT write raw bytes to disk.
    /// </summary>
    Task<byte[]> DownloadAttachmentToMemoryAsync(
        string downloadUrl,
        CancellationToken cancellationToken = default);
}
