namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Unified PII detection span produced by Layer 2 (Deterministic) and Layer 3 (Presidio NLP).
/// Serves as the Single Source of Truth for both text anonymization and OCR image box mapping.
/// SECURITY RULE (RODO): Never store or log the raw matched substring for [Start..End].
/// </summary>
public sealed record PiiSpan(
    int Start,
    int End,
    RedactionLayer Layer,
    string EntityType,
    string Replacement,
    double Score);
