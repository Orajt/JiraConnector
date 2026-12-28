namespace JiraConnector.Cli.Models.Configuration;

/// <summary>
/// Configuration for local offline Presidio Docker services (bound exclusively to 127.0.0.1).
/// </summary>
public sealed class PresidioOptions
{
    public string AnalyzerBaseUrl { get; set; } = "http://127.0.0.1:5002";
    public string ImageRedactorBaseUrl { get; set; } = "http://127.0.0.1:5003";
    public string Language { get; set; } = "pl";
    public double ScoreThreshold { get; set; } = 0.75;
    public List<string> Entities { get; set; } = ["PERSON", "LOCATION"];
    public string AllowlistPath { get; set; } = "allowlist.yaml";
    public int RequestTimeoutSeconds { get; set; } = 60;
    public int OcrPaddingPx { get; set; } = 3;
}
