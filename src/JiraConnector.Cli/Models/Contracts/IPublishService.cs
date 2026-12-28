using JiraConnector.Cli.Models.Export;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Publishes refined Markdown back to Jira (Wiki Markup) after PlaceholderScanner validation.
/// Supports --dry-run and archives published files to output/YYYY-MM-DD/published/.
/// </summary>
public interface IPublishService
{
    Task<IReadOnlyList<PublishResult>> PublishAsync(
        string inputPath,
        string bundleDirectory,
        bool dryRun,
        bool asComment = false,
        CancellationToken cancellationToken = default);
}
