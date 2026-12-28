namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Result of in-memory image redaction via local Presidio Image Redactor (127.0.0.1:5003).
/// Raw source bytes are never persisted to disk.
/// </summary>
public sealed class RedactedImageResult
{
    public required string SourceCategory { get; init; } // "Jira" or "Confluence"
    public required string SourceFolder { get; init; }   // e.g. "PROJ-123" or "98765_architektura"
    public required string OriginalFileName { get; init; }
    public required string RedactedFileName { get; init; } // e.g. "screen_REDACTED.png"
    public required byte[] RedactedBytes { get; init; }
}
