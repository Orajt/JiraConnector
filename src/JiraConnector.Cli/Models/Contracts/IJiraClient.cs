using JiraConnector.Cli.Models.Jira;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Jira REST API v2 client supporting Cloud (Basic Auth + 410 Gone fallback to /search/jql)
/// and Data Center (Bearer PAT).
/// </summary>
public interface IJiraClient
{
    Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(
        string? jqlOverride = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads an image attachment exclusively into memory (RAM).
    /// Implementations MUST NOT write raw bytes to disk.
    /// </summary>
    Task<byte[]> DownloadAttachmentToMemoryAsync(
        string contentUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates issue description (or adds a refinement comment) with Jira Wiki Markup.
    /// Used by the `publish` CLI command.
    /// </summary>
    Task UpdateIssueDescriptionAsync(
        string issueKey,
        string jiraWikiDescription,
        CancellationToken cancellationToken = default);

    Task AddCommentAsync(
        string issueKey,
        string jiraWikiComment,
        CancellationToken cancellationToken = default);
}
