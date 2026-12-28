namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Result returned by local OCR service POST /ocr-extract (RAM-only).
/// SECURITY RULE (RODO): Never log raw Text or word values.
/// </summary>
public sealed record OcrExtractResult(
    string Text,
    IReadOnlyList<OcrWordBox> Words,
    int ImageWidth,
    int ImageHeight);
