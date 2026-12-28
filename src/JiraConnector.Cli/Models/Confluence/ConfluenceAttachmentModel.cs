using JiraConnector.Cli.Models.Anonymization;

namespace JiraConnector.Cli.Models.Confluence;

public sealed class ConfluenceAttachmentModel
{
    public string Id { get; init; } = string.Empty;
    public required string FileName { get; init; }
    public string MimeType { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string DownloadUrl { get; init; } = string.Empty;
    public bool IsImage { get; init; }
    public bool IsDownloadableDocument => QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv(FileName);
}
