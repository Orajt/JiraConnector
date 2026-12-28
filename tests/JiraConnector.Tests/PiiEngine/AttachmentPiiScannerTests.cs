using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Jira;
using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class AttachmentPiiScannerTests
{
    private const string SyntheticPesel = "44051401359";
    private const string SyntheticName = "Jan Kowalski";

    [Fact]
    public async Task XlsxWithSyntheticPii_DetectsCategoriesWithoutModifyingBytes()
    {
        var xlsxBytes = CreateXlsxBytes([
            ["Nagłówek", "Wartość"],
            [SyntheticName, SyntheticPesel]
        ]);

        var extraction = AttachmentPiiScanner.ExtractText(xlsxBytes, "dane.xlsx");
        Assert.True(extraction.Success);
        Assert.Contains(SyntheticName, extraction.Text);
        Assert.Contains(SyntheticPesel, extraction.Text);

        var pipeline = CreatePipeline(xlsxBytes, DetectSyntheticName);
        var bundle = await pipeline.SanitizeBundleAsync(
            [CreateIssueWithAttachment("dane.xlsx", xlsxBytes.Length)],
            new ConfluenceFetchResult(),
            "jql",
            new DateOnly(2026, 12, 27));

        var quarantined = Assert.Single(bundle.QuarantinedAttachments);
        Assert.True(quarantined.WasScanned);
        Assert.True(quarantined.ContainsPii);
        Assert.Equal(2, quarantined.DetectedPiiCount);
        Assert.Contains("PESEL", quarantined.DetectedCategories);
        Assert.Contains("PERSON", quarantined.DetectedCategories);
        Assert.Equal(xlsxBytes, quarantined.Bytes);
    }

    [Fact]
    public async Task DocxWithSyntheticPii_DetectsCategoriesInBodyAndTable()
    {
        var docxBytes = CreateDocxBytes(
            paragraphs: [$"Zgłaszający: {SyntheticName}"],
            tableCells: [["PESEL", SyntheticPesel]]);

        var extraction = AttachmentPiiScanner.ExtractText(docxBytes, "opis.docx");
        Assert.True(extraction.Success);
        Assert.Contains(SyntheticName, extraction.Text);
        Assert.Contains(SyntheticPesel, extraction.Text);

        var pipeline = CreatePipeline(docxBytes, DetectSyntheticName);
        var bundle = await pipeline.SanitizeBundleAsync(
            [CreateIssueWithAttachment("opis.docx", docxBytes.Length)],
            new ConfluenceFetchResult(),
            "jql",
            new DateOnly(2026, 12, 27));

        var quarantined = Assert.Single(bundle.QuarantinedAttachments);
        Assert.True(quarantined.WasScanned);
        Assert.True(quarantined.ContainsPii);
        Assert.Contains("PESEL", quarantined.DetectedCategories);
        Assert.Contains("PERSON", quarantined.DetectedCategories);
    }

    [Fact]
    public async Task CsvWithBomAndSyntheticPii_DetectsCategories()
    {
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes($"Imie;PESEL\n{SyntheticName};{SyntheticPesel}\n");
        byte[] csvBytes = [.. bom, .. body];

        var extraction = AttachmentPiiScanner.ExtractText(csvBytes, "lista.csv");
        Assert.True(extraction.Success);
        Assert.Contains(SyntheticName, extraction.Text);
        Assert.Contains(SyntheticPesel, extraction.Text);
        Assert.False(extraction.Text.StartsWith('\uFEFF'));

        var pipeline = CreatePipeline(csvBytes, DetectSyntheticName);
        var bundle = await pipeline.SanitizeBundleAsync(
            [CreateIssueWithAttachment("lista.csv", csvBytes.Length)],
            new ConfluenceFetchResult(),
            "jql",
            new DateOnly(2026, 12, 27));

        var quarantined = Assert.Single(bundle.QuarantinedAttachments);
        Assert.True(quarantined.WasScanned);
        Assert.True(quarantined.ContainsPii);
        Assert.Contains("PESEL", quarantined.DetectedCategories);
        Assert.Contains("PERSON", quarantined.DetectedCategories);
    }

    [Fact]
    public async Task CleanXlsx_ReportsScannedWithNoPii()
    {
        var xlsxBytes = CreateXlsxBytes([
            ["Kolumna", "Opis"],
            ["Kwota", "1450,00 PLN"]
        ]);

        var pipeline = CreatePipeline(xlsxBytes, _ => []);
        var bundle = await pipeline.SanitizeBundleAsync(
            [CreateIssueWithAttachment("czysty.xlsx", xlsxBytes.Length)],
            new ConfluenceFetchResult(),
            "jql",
            new DateOnly(2026, 12, 27));

        var quarantined = Assert.Single(bundle.QuarantinedAttachments);
        Assert.True(quarantined.WasScanned);
        Assert.False(quarantined.ContainsPii);
        Assert.Equal(0, quarantined.DetectedPiiCount);
        Assert.Empty(quarantined.DetectedCategories);
        Assert.DoesNotContain(bundle.RedactionSummary.Records, r => r.EntityType == "MANUAL_ANONYMIZATION_REQUIRED");
    }

    [Fact]
    public async Task LegacyXlsAndCorruptXlsx_ReportNotScanned()
    {
        var badBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02 };

        var xlsExtraction = AttachmentPiiScanner.ExtractText(badBytes, "legacy.xls");
        Assert.False(xlsExtraction.Success);
        Assert.NotNull(xlsExtraction.Note);

        var corruptExtraction = AttachmentPiiScanner.ExtractText(badBytes, "corrupt.xlsx");
        Assert.False(corruptExtraction.Success);
        Assert.NotNull(corruptExtraction.Note);

        var pipeline = CreatePipeline(badBytes, _ => []);
        var bundle = await pipeline.SanitizeBundleAsync(
            [CreateIssueWithAttachment("corrupt.xlsx", badBytes.Length)],
            new ConfluenceFetchResult(),
            "jql",
            new DateOnly(2026, 12, 27));

        var quarantined = Assert.Single(bundle.QuarantinedAttachments);
        Assert.False(quarantined.WasScanned);
        Assert.False(quarantined.ContainsPii);
        Assert.NotNull(quarantined.ScanNote);
    }

    private static IReadOnlyList<PresidioEntityMatch> DetectSyntheticName(string text)
    {
        var idx = text.IndexOf(SyntheticName, StringComparison.Ordinal);
        return idx < 0
            ? []
            : [new PresidioEntityMatch("PERSON", idx, idx + SyntheticName.Length, 0.95)];
    }

    private static JiraIssueModel CreateIssueWithAttachment(string fileName, long sizeBytes) =>
        new()
        {
            Key = "SCAN-1",
            Summary = "Test skanu",
            Attachments =
            [
                new JiraAttachmentModel
                {
                    Id = "a1",
                    FileName = fileName,
                    ContentUrl = "https://jira.local/att/a1",
                    SizeBytes = sizeBytes
                }
            ]
        };

    private static AnonymizerPipeline CreatePipeline(
        byte[] attachmentBytes,
        Func<string, IReadOnlyList<PresidioEntityMatch>> analyzer)
    {
        return new AnonymizerPipeline(
            new FakePresidioClient(analyzer),
            new DeterministicRedactor(),
            CompiledAllowlist.Empty,
            new FakeJiraClient(attachmentBytes),
            new FakeConfluenceClient(),
            Options.Create(new PresidioOptions()),
            Options.Create(new ExportOptions()),
            NullLogger<AnonymizerPipeline>.Instance);
    }

    private static byte[] CreateXlsxBytes(string[][] rows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = doc.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var sheetData = new SheetData();
            worksheetPart.Worksheet = new Worksheet(sheetData);

            var sheets = workbookPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "Sheet1"
            });

            foreach (var values in rows)
            {
                var row = new Row();
                foreach (var value in values)
                {
                    row.Append(new Cell
                    {
                        DataType = CellValues.InlineString,
                        InlineString = new InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(value))
                    });
                }

                sheetData.Append(row);
            }

            workbookPart.Workbook.Save();
        }

        return ms.ToArray();
    }

    private static byte[] CreateDocxBytes(string[] paragraphs, string[][] tableCells)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            var body = new Body();
            mainPart.Document = new Document(body);

            foreach (var text in paragraphs)
            {
                body.Append(new Paragraph(new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text(text))));
            }

            var table = new DocumentFormat.OpenXml.Wordprocessing.Table();
            foreach (var rowValues in tableCells)
            {
                var tr = new TableRow();
                foreach (var val in rowValues)
                {
                    tr.Append(new TableCell(new Paragraph(new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text(val)))));
                }

                table.Append(tr);
            }

            body.Append(table);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private sealed class FakePresidioClient(Func<string, IReadOnlyList<PresidioEntityMatch>> analyzer) : IPresidioClient
    {
        public Task<IReadOnlyList<PresidioEntityMatch>> AnalyzeTextAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(analyzer(text));

        public Task<OcrExtractResult> ExtractOcrAsync(byte[] imageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(new OcrExtractResult(string.Empty, [], 0, 0));

        public Task<byte[]> ApplyRedactionBoxesAsync(byte[] imageBytes, string fileName, IReadOnlyList<BoundingBox> boxes, int padding = 3, CancellationToken cancellationToken = default)
            => Task.FromResult(imageBytes);

        public Task<byte[]> RedactImageAsync(byte[] rawImageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(rawImageBytes);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeJiraClient(byte[] bytes) : IJiraClient
    {
        public Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(string? jqlOverride = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<JiraIssueModel>>([]);

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string contentUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(bytes);

        public Task UpdateIssueDescriptionAsync(string issueKey, string jiraWikiDescription, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task AddCommentAsync(string issueKey, string jiraWikiComment, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeConfluenceClient : IConfluenceClient
    {
        public Task<ConfluenceFetchResult> FetchLinkedPagesAsync(IReadOnlyList<JiraIssueModel> issues, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConfluenceFetchResult());

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string downloadUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<byte>());
    }
}
