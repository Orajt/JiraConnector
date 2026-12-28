using System.Net;
using System.Text;
using System.Text.Json;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class PresidioClientTests
{
    [Theory]
    [InlineData("http://example.com:5002")]
    [InlineData("https://presidio.external.gov.pl")]
    [InlineData("http://192.168.1.10:5002")]
    [InlineData("ftp://127.0.0.1:5002")]
    public void Constructor_RejectsNonLoopbackOrUnsupportedEndpoint(string badUrl)
    {
        var options = Options.Create(new PresidioOptions
        {
            AnalyzerBaseUrl = badUrl,
            ImageRedactorBaseUrl = "http://127.0.0.1:5003"
        });

        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        Assert.Throws<InvalidOperationException>(() =>
            new PresidioClient(httpClient, options, NullLogger<PresidioClient>.Instance));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5002", "http://127.0.0.1:5003")]
    [InlineData("http://localhost:5002", "http://localhost:5003")]
    [InlineData("http://[::1]:5002", "http://[::1]:5003")]
    public void Constructor_AllowsLoopbackEndpoints(string analyzerUrl, string redactorUrl)
    {
        var options = Options.Create(new PresidioOptions
        {
            AnalyzerBaseUrl = analyzerUrl,
            ImageRedactorBaseUrl = redactorUrl
        });

        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        var client = new PresidioClient(httpClient, options, NullLogger<PresidioClient>.Instance);
        Assert.NotNull(client);
    }

    [Fact]
    public async Task AnalyzeTextAsync_PostsDefaultPersonAndLocationWith075Threshold()
    {
        string? capturedBody = null;
        Uri? capturedUri = null;

        var handler = new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync();
            const string json = """
                [
                  { "entity_type": "PERSON", "start": 0, "end": 12, "score": 0.91 },
                  { "entity_type": "LOCATION", "start": 16, "end": 25, "score": 0.78 }
                ]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new PresidioOptions());
        Assert.Equal(0.75, options.Value.ScoreThreshold);
        Assert.Equal(["PERSON", "LOCATION"], options.Value.Entities);
        Assert.Equal(3, options.Value.OcrPaddingPx);

        using var httpClient = new HttpClient(handler);
        var client = new PresidioClient(httpClient, options, NullLogger<PresidioClient>.Instance);

        var matches = await client.AnalyzeTextAsync("Jan Kowalski z Warszawy.");

        Assert.Equal("http://127.0.0.1:5002/analyze", capturedUri?.AbsoluteUri);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        Assert.Equal("pl", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(0.75, doc.RootElement.GetProperty("score_threshold").GetDouble());
        var entities = doc.RootElement.GetProperty("entities").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["PERSON", "LOCATION"], entities);

        Assert.Equal(2, matches.Count);
        Assert.Equal("PERSON", matches[0].EntityType);
        Assert.Equal(0, matches[0].Start);
        Assert.Equal(12, matches[0].End);
        Assert.Equal(0.91, matches[0].Score);
    }

    [Fact]
    public async Task ExtractOcrAsync_PostsMultipartImageFromRamAndParsesWordBoxes()
    {
        var rawBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x01, 0x02 };
        Uri? capturedUri = null;
        byte[]? capturedImagePart = null;

        var handler = new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            var multipart = req.Content as MultipartFormDataContent;
            Assert.NotNull(multipart);
            var imagePart = multipart.FirstOrDefault(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "image");
            Assert.NotNull(imagePart);
            capturedImagePart = await imagePart.ReadAsByteArrayAsync();

            const string json = """
                {
                  "text": "Jan Kowalski",
                  "words": [
                    { "text": "Jan", "start": 0, "end": 3, "x": 10, "y": 20, "width": 30, "height": 14, "confidence": 96.1 },
                    { "text": "Kowalski", "start": 4, "end": 12, "x": 45, "y": 20, "width": 70, "height": 14, "confidence": 94.5 }
                  ],
                  "image_width": 800,
                  "image_height": 600
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new PresidioClient(httpClient, Options.Create(new PresidioOptions()), NullLogger<PresidioClient>.Instance);

        var ocr = await client.ExtractOcrAsync(rawBytes, "form.png");

        Assert.Equal("http://127.0.0.1:5003/ocr-extract", capturedUri?.AbsoluteUri);
        Assert.Equal(rawBytes, capturedImagePart);
        Assert.Equal("Jan Kowalski", ocr.Text);
        Assert.Equal(800, ocr.ImageWidth);
        Assert.Equal(600, ocr.ImageHeight);
        Assert.Equal(2, ocr.Words.Count);
        Assert.Equal(new OcrWordBox("Kowalski", 4, 12, 45, 20, 70, 14, 94.5), ocr.Words[1]);
    }

    [Fact]
    public async Task ApplyRedactionBoxesAsync_PostsImageBoxesAndPaddingAndReturnsPngBytes()
    {
        var rawBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x01, 0x02 };
        var expectedPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0xFF, 0xEE };
        var boxes = new List<BoundingBox> { new(10, 20, 40, 14) };

        Uri? capturedUri = null;
        string? capturedBoxesJson = null;
        string? capturedPadding = null;
        byte[]? capturedImagePart = null;

        var handler = new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            var multipart = req.Content as MultipartFormDataContent;
            Assert.NotNull(multipart);

            capturedImagePart = await multipart.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "image").ReadAsByteArrayAsync();
            capturedBoxesJson = await multipart.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "boxes").ReadAsStringAsync();
            capturedPadding = await multipart.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "padding").ReadAsStringAsync();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedPng)
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new PresidioClient(httpClient, Options.Create(new PresidioOptions()), NullLogger<PresidioClient>.Instance);

        var result = await client.ApplyRedactionBoxesAsync(rawBytes, "form.png", boxes, padding: 5);

        Assert.Equal("http://127.0.0.1:5003/apply-boxes", capturedUri?.AbsoluteUri);
        Assert.Equal(rawBytes, capturedImagePart);
        Assert.Equal("5", capturedPadding);
        Assert.Equal(expectedPng, result);

        Assert.NotNull(capturedBoxesJson);
        using var doc = JsonDocument.Parse(capturedBoxesJson);
        var boxEl = doc.RootElement[0];
        Assert.Equal(10, boxEl.GetProperty("x").GetInt32());
        Assert.Equal(20, boxEl.GetProperty("y").GetInt32());
        Assert.Equal(40, boxEl.GetProperty("width").GetInt32());
        Assert.Equal(14, boxEl.GetProperty("height").GetInt32());
    }

    [Fact]
    public async Task IsHealthyAsync_ReturnsTrueOnlyWhenBothServicesHealthy()
    {
        var handler = new RecordingHandler(req =>
        {
            if (req.RequestUri!.Port == 5002)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        var options = Options.Create(new PresidioOptions());
        using var httpClient = new HttpClient(handler);
        var client = new PresidioClient(httpClient, options, NullLogger<PresidioClient>.Instance);

        Assert.False(await client.IsHealthyAsync());
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _callback;

        public RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback)
        {
            _callback = callback;
        }

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> callback)
            : this(req => Task.FromResult(callback(req)))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _callback(request);
        }
    }
}
