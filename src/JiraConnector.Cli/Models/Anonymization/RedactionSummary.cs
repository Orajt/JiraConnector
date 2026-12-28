namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Aggregate redaction statistics for _redaction_report.md (zero raw PII).
/// </summary>
public sealed class RedactionSummary
{
    public List<RedactionRecord> Records { get; } = [];
    public int PseudonymizedUsersCount { get; set; }
    public int RedactedImagesCount { get; set; }
    public int SkippedNonImageAttachmentsCount { get; set; }
    public int FailedImageRedactionsCount { get; set; }

    public Dictionary<string, int> CountsByEntityType =>
        Records
            .GroupBy(r => r.EntityType, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    public Dictionary<RedactionLayer, int> CountsByLayer =>
        Records
            .GroupBy(r => r.Layer)
            .ToDictionary(g => g.Key, g => g.Count());
}
