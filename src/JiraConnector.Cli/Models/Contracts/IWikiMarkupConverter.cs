namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Converts refined Markdown back to Jira Wiki Markup (API v2) for `publish`.
/// </summary>
public interface IWikiMarkupConverter
{
    string ConvertMarkdownToJiraWiki(string markdown);
}
