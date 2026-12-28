using JiraConnector.Cli.Models.Export;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Exports a sanitized ExportBundle to output/YYYY-MM-DD/ with YAML frontmatter,
/// relative paths, _index.md, _redaction_report.md (zero PII), and _quarantine_images/.
/// </summary>
public interface IMarkdownExporter
{
    Task<string> ExportAsync(
        ExportBundle bundle,
        string? outputRootOverride = null,
        CancellationToken cancellationToken = default);
}
