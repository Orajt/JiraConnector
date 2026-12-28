namespace JiraConnector.Cli.Models.Anonymization;

public enum RedactionLayer
{
    Layer1Metadata = 1,
    Layer2Deterministic = 2,
    Layer3PresidioNlp = 3,
    Layer4ImageOcr = 4
}
