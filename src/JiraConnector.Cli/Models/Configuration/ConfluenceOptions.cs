namespace JiraConnector.Cli.Models.Configuration;

/// <summary>
/// Configuration for Confluence integration (max depth L2).
/// Secrets (Email, ApiToken, PersonalAccessToken) MUST be supplied via dotnet user-secrets
/// or JIRACONNECTOR_Confluence__* environment variables — never committed to appsettings.json.
/// </summary>
public sealed class ConfluenceOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public AtlassianAuthMode AuthMode { get; set; } = AtlassianAuthMode.Cloud;
    public int MaxL2PagesPerL1 { get; set; } = 5;
    public List<string> AllowedSpaces { get; set; } = [];

    // Secrets — bound exclusively via User Secrets or Environment Variables
    // If omitted, ConfluenceClient may fall back to Jira credentials when AuthMode matches.
    public string? Email { get; set; }
    public string? ApiToken { get; set; }
    public string? PersonalAccessToken { get; set; }
}
