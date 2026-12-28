using JiraConnector.Cli.Models.Anonymization;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// HTTP client for local offline Presidio Docker containers (127.0.0.1:5002 and 127.0.0.1:5003).
/// </summary>
public interface IPresidioClient
{
    Task<IReadOnlyList<PresidioEntityMatch>> AnalyzeTextAsync(
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts OCR text and word bounding boxes from raw image bytes in RAM via POST /ocr-extract.
    /// </summary>
    Task<OcrExtractResult> ExtractOcrAsync(
        byte[] imageBytes,
        string fileName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies pixel bounding box redactions to raw image bytes in RAM via POST /apply-boxes
    /// and returns PNG image bytes.
    /// </summary>
    Task<byte[]> ApplyRedactionBoxesAsync(
        byte[] imageBytes,
        string fileName,
        IReadOnlyList<BoundingBox> boxes,
        int padding = 3,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Legacy direct image redaction endpoint (POST /redact).
    /// Prefer ExtractOcrAsync + AnonymizerPipeline.DetectPiiSpansAsync + ApplyRedactionBoxesAsync.
    /// </summary>
    Task<byte[]> RedactImageAsync(
        byte[] rawImageBytes,
        string fileName,
        CancellationToken cancellationToken = default);

    Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default);
}
