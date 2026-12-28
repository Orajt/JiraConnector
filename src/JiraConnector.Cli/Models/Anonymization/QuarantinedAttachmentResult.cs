namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Represents a downloaded Office/CSV attachment stored in _quarantine_attachments/
/// (outside ready_for_claude/) with read-only PII scan metadata (ZERO raw PII).
/// </summary>
public sealed class QuarantinedAttachmentResult
{
    private static readonly HashSet<string> DownloadableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx",
        ".xls",
        ".docx",
        ".doc",
        ".csv"
    };

    public required string SourceType { get; init; }
    public required string SourceId { get; init; }
    public string? SourceSlug { get; init; }
    public required string FileName { get; init; }
    public required byte[] Bytes { get; init; }

    public bool WasScanned { get; init; }
    public bool ContainsPii => DetectedPiiCount > 0;
    public int DetectedPiiCount { get; init; }
    public IReadOnlyList<string> DetectedCategories { get; init; } = [];
    public string? ScanNote { get; init; }

    public static bool IsDownloadableOfficeOrCsv(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(extension) && DownloadableExtensions.Contains(extension);
    }
}
