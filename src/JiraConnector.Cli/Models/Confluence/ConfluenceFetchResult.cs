namespace JiraConnector.Cli.Models.Confluence;

public sealed class ConfluenceFetchResult
{
    public List<ConfluencePageModel> Pages { get; init; } = [];
    public int DeduplicatedHits { get; set; }
    public int SkippedOutOfScopeLinks { get; set; }
    public int SkippedDisallowedSpaceLinks { get; set; }
    public int SkippedL2LimitLinks { get; set; }
}
