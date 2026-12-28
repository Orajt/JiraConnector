namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Span returned by local Presidio Analyzer (127.0.0.1:5002).
/// Never log the matched substring from the source text.
/// </summary>
public sealed record PresidioEntityMatch(
    string EntityType,
    int Start,
    int End,
    double Score);
