namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// OCR word with character offsets inside OcrExtractResult.Text and pixel bounding box.
/// SECURITY RULE (RODO): Never log raw Text values in logs or audit reports.
/// </summary>
public sealed record OcrWordBox(
    string Text,
    int Start,
    int End,
    int X,
    int Y,
    int Width,
    int Height,
    double Confidence);
