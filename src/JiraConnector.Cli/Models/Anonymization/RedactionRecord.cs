namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Audit record of a redaction event.
/// SECURITY RULE (RODO): Must NEVER store raw original PII values or surrounding text snippets.
/// </summary>
public sealed record RedactionRecord(
    RedactionLayer Layer,
    string EntityType,
    string SourceId,
    string FieldName,
    double? Score = null);
