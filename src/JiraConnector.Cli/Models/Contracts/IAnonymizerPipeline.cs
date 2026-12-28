using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Export;
using JiraConnector.Cli.Models.Jira;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// 3-layer text anonymization + in-memory image redaction pipeline.
/// Layer 1: Metadata pseudonymization ([Użytkownik_N])
/// Layer 2: Deterministic regex + checksums (NEVER bypassed by allowlist.yaml)
/// Layer 3: Presidio NLP (filtered by allowlist.yaml, overlapping spans resolved by score)
/// Layer 4: RAM-only image OCR redaction via presidio-image-redactor
/// </summary>
public interface IAnonymizerPipeline
{
    Task<ExportBundle> SanitizeBundleAsync(
        IReadOnlyList<JiraIssueModel> rawIssues,
        ConfluenceFetchResult rawConfluence,
        string executedJql,
        DateOnly bundleDate,
        CancellationToken cancellationToken = default);

    Task<string> AnonymizeTextAsync(
        string text,
        string sourceId,
        string fieldName,
        RedactionSummary summary,
        CancellationToken cancellationToken = default);
}
