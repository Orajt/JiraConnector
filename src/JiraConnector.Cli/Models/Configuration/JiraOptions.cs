namespace JiraConnector.Cli.Models.Configuration;

/// <summary>
/// Configuration for Jira REST API v2 integration.
/// Secrets (Email, ApiToken, PersonalAccessToken) MUST be supplied via dotnet user-secrets
/// or JIRACONNECTOR_Jira__* environment variables — never committed to appsettings.json.
/// </summary>
public sealed class JiraOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public AtlassianAuthMode AuthMode { get; set; } = AtlassianAuthMode.Cloud;

    /// <summary>
    /// Default JQL targeting tasks awaiting refinement or in To Do / Do zrobienia.
    /// </summary>
    public string DefaultJql { get; set; } = "status IN (\"ToRefinement\", \"To Do\", \"Do zrobienia\")";

    /// <summary>
    /// Optional custom field ID for Acceptance Criteria (e.g. "customfield_10100").
    /// </summary>
    public string? AcceptanceCriteriaFieldId { get; set; }

    public int MaxResultsPerPage { get; set; } = 50;

    // Secrets — bound exclusively via User Secrets or Environment Variables
    public string? Email { get; set; }
    public string? ApiToken { get; set; }
    public string? PersonalAccessToken { get; set; }
}
