namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Deserialized allowlist.yaml configuration.
/// Applies EXCLUSIVELY to Layer 3 (Presidio NLP). NEVER bypasses Layer 1 or Layer 2.
/// </summary>
public sealed class AllowlistConfig
{
    public List<string> Exact { get; set; } = [];
    public List<string> Regex { get; set; } = [];
}
