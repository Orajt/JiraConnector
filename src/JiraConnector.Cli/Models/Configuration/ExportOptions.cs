namespace JiraConnector.Cli.Models.Configuration;

public sealed class ExportOptions
{
    public string OutputRootDirectory { get; set; } = "output";
    public List<string> SupportedImageExtensions { get; set; } = [".png", ".jpg", ".jpeg", ".webp"];
    public long MaxAttachmentSizeBytes { get; set; } = 20 * 1024 * 1024;
}
