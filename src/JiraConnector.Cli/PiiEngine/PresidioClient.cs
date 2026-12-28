using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// HTTP client for local offline Presidio Analyzer (127.0.0.1:5002) and OCR/Image-Box service (127.0.0.1:5003).
/// Enforces loopback-only endpoints so data can never leave the local machine.
/// Images are processed exclusively in RAM (byte[] / MemoryStream) and never written to disk.
/// Raw text, OCR content, and matched PII values are never logged.
/// </summary>
public sealed class PresidioClient : IPresidioClient
{
    private static readonly string[] DefaultEntities = ["PERSON", "LOCATION"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly PresidioOptions _options;
    private readonly ILogger<PresidioClient> _logger;
    private readonly Uri _analyzerBaseUri;
    private readonly Uri _imageRedactorBaseUri;

    public PresidioClient(
        HttpClient httpClient,
        IOptions<PresidioOptions> options,
        ILogger<PresidioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        _analyzerBaseUri = ValidateLoopbackUri(_options.AnalyzerBaseUrl, nameof(PresidioOptions.AnalyzerBaseUrl));
        _imageRedactorBaseUri = ValidateLoopbackUri(_options.ImageRedactorBaseUrl, nameof(PresidioOptions.ImageRedactorBaseUrl));

        if (_options.RequestTimeoutSeconds > 0)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(_options.RequestTimeoutSeconds);
        }
    }

    public async Task<IReadOnlyList<PresidioEntityMatch>> AnalyzeTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var endpoint = BuildEndpoint(_analyzerBaseUri, "analyze");
        var payload = new PresidioAnalyzeRequest(
            Text: text,
            Language: string.IsNullOrWhiteSpace(_options.Language) ? "pl" : _options.Language,
            ScoreThreshold: _options.ScoreThreshold,
            Entities: _options.Entities is { Count: > 0 } ? _options.Entities : DefaultEntities);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var results = await response.Content
            .ReadFromJsonAsync<List<PresidioAnalyzeResponseItem>>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (results is null || results.Count == 0)
        {
            return [];
        }

        var matches = new List<PresidioEntityMatch>(results.Count);
        foreach (var item in results)
        {
            if (string.IsNullOrWhiteSpace(item.EntityType))
            {
                continue;
            }

            matches.Add(new PresidioEntityMatch(item.EntityType, item.Start, item.End, item.Score));
        }

        _logger.LogDebug("Presidio analyzer returned {EntityCount} candidate entity span(s).", matches.Count);
        return matches;
    }

    public async Task<OcrExtractResult> ExtractOcrAsync(
        byte[] imageBytes,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        if (imageBytes.Length == 0)
        {
            throw new ArgumentException("Image byte buffer cannot be empty.", nameof(imageBytes));
        }

        var safeFileName = string.IsNullOrWhiteSpace(fileName)
            ? "image.png"
            : Path.GetFileName(fileName);

        var endpoint = BuildEndpoint(_imageRedactorBaseUri, "ocr-extract");

        using var form = new MultipartFormDataContent();
        using var imageStream = new MemoryStream(imageBytes, writable: false);
        using var imageContent = new StreamContent(imageStream);
        imageContent.Headers.ContentType = new MediaTypeHeaderValue(ResolveImageMediaType(safeFileName));
        form.Add(imageContent, "image", safeFileName);

        using var response = await _httpClient.PostAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var dto = await response.Content
            .ReadFromJsonAsync<OcrExtractResponseDto>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (dto is null)
        {
            return new OcrExtractResult(string.Empty, [], 0, 0);
        }

        var words = dto.Words is null
            ? []
            : dto.Words
                .Select(w => new OcrWordBox(
                    w.Text ?? string.Empty,
                    w.Start,
                    w.End,
                    w.X,
                    w.Y,
                    w.Width,
                    w.Height,
                    w.Confidence))
                .ToList();

        _logger.LogDebug(
            "OCR extract completed in RAM ({WordCount} word box(es), {Width}x{Height} px).",
            words.Count,
            dto.ImageWidth,
            dto.ImageHeight);

        return new OcrExtractResult(dto.Text ?? string.Empty, words, dto.ImageWidth, dto.ImageHeight);
    }

    public async Task<byte[]> ApplyRedactionBoxesAsync(
        byte[] imageBytes,
        string fileName,
        IReadOnlyList<BoundingBox> boxes,
        int padding = 3,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        ArgumentNullException.ThrowIfNull(boxes);
        if (imageBytes.Length == 0)
        {
            throw new ArgumentException("Image byte buffer cannot be empty.", nameof(imageBytes));
        }

        var safeFileName = string.IsNullOrWhiteSpace(fileName)
            ? "image.png"
            : Path.GetFileName(fileName);

        var endpoint = BuildEndpoint(_imageRedactorBaseUri, "apply-boxes");

        using var form = new MultipartFormDataContent();
        using var imageStream = new MemoryStream(imageBytes, writable: false);
        using var imageContent = new StreamContent(imageStream);
        imageContent.Headers.ContentType = new MediaTypeHeaderValue(ResolveImageMediaType(safeFileName));
        form.Add(imageContent, "image", safeFileName);

        var boxesJson = JsonSerializer.Serialize(boxes, JsonOptions);
        using var boxesContent = new StringContent(boxesJson, Encoding.UTF8, "application/json");
        form.Add(boxesContent, "boxes");

        using var paddingContent = new StringContent(padding.ToString(System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8, "text/plain");
        form.Add(paddingContent, "padding");

        using var response = await _httpClient.PostAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var outputMemory = new MemoryStream();
        await responseStream.CopyToAsync(outputMemory, cancellationToken).ConfigureAwait(false);

        var outputBytes = outputMemory.ToArray();
        _logger.LogDebug(
            "OCR apply-boxes processed image in RAM ({BoxCount} box(es), padding={Padding}px, {InputBytes} -> {OutputBytes} bytes).",
            boxes.Count,
            padding,
            imageBytes.Length,
            outputBytes.Length);

        return outputBytes;
    }

    public async Task<byte[]> RedactImageAsync(
        byte[] rawImageBytes,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawImageBytes);
        if (rawImageBytes.Length == 0)
        {
            throw new ArgumentException("Image byte buffer cannot be empty.", nameof(rawImageBytes));
        }

        var safeFileName = string.IsNullOrWhiteSpace(fileName)
            ? "image.png"
            : Path.GetFileName(fileName);

        var endpoint = BuildEndpoint(_imageRedactorBaseUri, "redact");

        using var form = new MultipartFormDataContent();
        using var imageStream = new MemoryStream(rawImageBytes, writable: false);
        using var imageContent = new StreamContent(imageStream);
        imageContent.Headers.ContentType = new MediaTypeHeaderValue(ResolveImageMediaType(safeFileName));
        form.Add(imageContent, "image", safeFileName);

        var analyzerParams = JsonSerializer.Serialize(new PresidioImageRedactParams(
            Language: string.IsNullOrWhiteSpace(_options.Language) ? "pl" : _options.Language,
            ScoreThreshold: _options.ScoreThreshold,
            Entities: _options.Entities is { Count: > 0 } ? _options.Entities : DefaultEntities),
            JsonOptions);
        using var dataContent = new StringContent(analyzerParams, Encoding.UTF8, "application/json");
        form.Add(dataContent, "data");

        using var response = await _httpClient.PostAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var outputMemory = new MemoryStream();
        await responseStream.CopyToAsync(outputMemory, cancellationToken).ConfigureAwait(false);

        var redactedBytes = outputMemory.ToArray();
        _logger.LogDebug(
            "Presidio image redactor processed image in RAM ({InputBytes} -> {OutputBytes} bytes).",
            rawImageBytes.Length,
            redactedBytes.Length);

        return redactedBytes;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        var analyzerHealthy = await CheckHealthAsync(_analyzerBaseUri, "analyzer", cancellationToken).ConfigureAwait(false);
        var redactorHealthy = await CheckHealthAsync(_imageRedactorBaseUri, "image-redactor", cancellationToken).ConfigureAwait(false);
        return analyzerHealthy && redactorHealthy;
    }

    public static Uri ValidateLoopbackUri(string rawUrl, string optionName)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"Invalid URI configured for {optionName}.");
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException($"Unsupported URI scheme for {optionName}. Only http/https loopback URLs are allowed.");
        }

        var isLoopback = uri.IsLoopback;
        if (!isLoopback && IPAddress.TryParse(uri.Host, out var ipAddress))
        {
            isLoopback = IPAddress.IsLoopback(ipAddress);
        }

        if (!isLoopback)
        {
            throw new InvalidOperationException(
                $"Security policy violation: {optionName} must point to a local loopback address (127.0.0.1, localhost, or ::1).");
        }

        return uri;
    }

    private async Task<bool> CheckHealthAsync(Uri baseUri, string serviceName, CancellationToken cancellationToken)
    {
        try
        {
            var endpoint = BuildEndpoint(baseUri, "health");
            using var response = await _httpClient.GetAsync(endpoint, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Presidio {ServiceName} health check returned status {StatusCode}.", serviceName, (int)response.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Presidio {ServiceName} health check failed ({ErrorType}).", serviceName, ex.GetType().Name);
            return false;
        }
    }

    private static Uri BuildEndpoint(Uri baseUri, string relativePath)
    {
        var baseString = baseUri.AbsoluteUri.EndsWith('/')
            ? baseUri.AbsoluteUri
            : baseUri.AbsoluteUri + "/";
        return new Uri(new Uri(baseString), relativePath.TrimStart('/'));
    }

    private static string ResolveImageMediaType(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }

    private sealed record PresidioAnalyzeRequest(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("language")] string Language,
        [property: JsonPropertyName("score_threshold")] double ScoreThreshold,
        [property: JsonPropertyName("entities")] IReadOnlyList<string> Entities);

    private sealed record PresidioImageRedactParams(
        [property: JsonPropertyName("language")] string Language,
        [property: JsonPropertyName("score_threshold")] double ScoreThreshold,
        [property: JsonPropertyName("entities")] IReadOnlyList<string> Entities);

    private sealed class PresidioAnalyzeResponseItem
    {
        [JsonPropertyName("entity_type")]
        public string EntityType { get; set; } = string.Empty;

        [JsonPropertyName("start")]
        public int Start { get; set; }

        [JsonPropertyName("end")]
        public int End { get; set; }

        [JsonPropertyName("score")]
        public double Score { get; set; }
    }

    private sealed class OcrExtractResponseDto
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("words")]
        public List<OcrWordBoxDto>? Words { get; set; }

        [JsonPropertyName("image_width")]
        public int ImageWidth { get; set; }

        [JsonPropertyName("image_height")]
        public int ImageHeight { get; set; }
    }

    private sealed class OcrWordBoxDto
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("start")]
        public int Start { get; set; }

        [JsonPropertyName("end")]
        public int End { get; set; }

        [JsonPropertyName("x")]
        public int X { get; set; }

        [JsonPropertyName("y")]
        public int Y { get; set; }

        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }

        [JsonPropertyName("confidence")]
        public double Confidence { get; set; }
    }
}
