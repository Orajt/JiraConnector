namespace JiraConnector.Cli.Models.Anonymization;

/// <summary>
/// Pixel bounding box for image redaction (sent to local OCR service POST /apply-boxes).
/// </summary>
public sealed record BoundingBox(
    int X,
    int Y,
    int Width,
    int Height);
