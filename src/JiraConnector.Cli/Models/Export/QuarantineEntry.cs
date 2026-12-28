namespace JiraConnector.Cli.Models.Export;

public sealed record QuarantineEntry(
    string SourceCategory,
    string SourceFolder,
    string FileName,
    string QuarantineFullPath,
    string TargetApprovedFullPath);
