using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// Read-only, RAM-only text extractor for Office/CSV attachments (.xlsx, .docx, .csv)
/// used strictly to suggest whether a quarantined file contains PII.
/// Never writes to disk and never modifies attachment bytes.
/// </summary>
public static class AttachmentPiiScanner
{
    public const int MaxExtractedChars = 2_000_000;
    private const string UnsupportedOrCorruptNote = "Format binarny lub uszkodzony — sprawdź ręcznie";

    public static AttachmentTextExtractionResult ExtractText(byte[] bytes, string fileName)
    {
        if (bytes is null || bytes.Length == 0 || string.IsNullOrWhiteSpace(fileName))
        {
            return new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote);
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        try
        {
            return ext switch
            {
                ".xlsx" => ExtractXlsx(bytes),
                ".docx" => ExtractDocx(bytes),
                ".csv" => ExtractCsv(bytes),
                ".xls" or ".doc" => new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote),
                _ => new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote)
            };
        }
        catch
        {
            return new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote);
        }
    }

    private static AttachmentTextExtractionResult ExtractXlsx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var document = SpreadsheetDocument.Open(ms, false);
        var workbookPart = document.WorkbookPart;
        if (workbookPart is null)
        {
            return new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote);
        }

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>()
            .Select(item => item.InnerText)
            .ToArray();

        var sb = new StringBuilder();
        foreach (var worksheetPart in workbookPart.WorksheetParts)
        {
            if (sb.Length >= MaxExtractedChars)
            {
                break;
            }

            var worksheet = worksheetPart.Worksheet;
            if (worksheet is null)
            {
                continue;
            }

            foreach (var row in worksheet.Descendants<Row>())
            {
                if (sb.Length >= MaxExtractedChars)
                {
                    break;
                }

                var rowHasContent = false;
                foreach (var cell in row.Elements<Cell>())
                {
                    var cellText = GetCellText(cell, sharedStrings);
                    if (string.IsNullOrWhiteSpace(cellText))
                    {
                        continue;
                    }

                    if (rowHasContent)
                    {
                        sb.Append(' ');
                    }

                    AppendBounded(sb, cellText);
                    rowHasContent = true;

                    if (sb.Length >= MaxExtractedChars)
                    {
                        break;
                    }
                }

                if (rowHasContent && sb.Length < MaxExtractedChars)
                {
                    sb.AppendLine();
                }
            }
        }

        return new AttachmentTextExtractionResult(true, sb.ToString(), null);
    }

    private static AttachmentTextExtractionResult ExtractDocx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var document = WordprocessingDocument.Open(ms, false);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null)
        {
            return new AttachmentTextExtractionResult(false, string.Empty, UnsupportedOrCorruptNote);
        }

        var sb = new StringBuilder();
        foreach (var paragraph in body.Descendants<Paragraph>())
        {
            if (sb.Length >= MaxExtractedChars)
            {
                break;
            }

            var text = paragraph.InnerText;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            AppendBounded(sb, text);
            if (sb.Length < MaxExtractedChars)
            {
                sb.AppendLine();
            }
        }

        return new AttachmentTextExtractionResult(true, sb.ToString(), null);
    }

    private static AttachmentTextExtractionResult ExtractCsv(byte[] bytes)
    {
        var startOffset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? 3
            : 0;

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        var text = utf8.GetString(bytes, startOffset, bytes.Length - startOffset);
        if (text.Length > MaxExtractedChars)
        {
            text = text[..MaxExtractedChars];
        }

        return new AttachmentTextExtractionResult(true, text, null);
    }

    private static string GetCellText(Cell cell, string[]? sharedStrings)
    {
        var dataType = cell.DataType?.Value;
        if (dataType == CellValues.SharedString)
        {
            if (sharedStrings is not null
                && int.TryParse(cell.CellValue?.Text, out var idx)
                && idx >= 0
                && idx < sharedStrings.Length)
            {
                return sharedStrings[idx];
            }

            return string.Empty;
        }

        if (dataType == CellValues.InlineString)
        {
            return cell.InlineString?.InnerText ?? string.Empty;
        }

        return cell.CellValue?.Text ?? cell.InnerText ?? string.Empty;
    }

    private static void AppendBounded(StringBuilder sb, string value)
    {
        var remaining = MaxExtractedChars - sb.Length;
        if (remaining <= 0)
        {
            return;
        }

        if (value.Length <= remaining)
        {
            sb.Append(value);
        }
        else
        {
            sb.Append(value, 0, remaining);
        }
    }
}

public sealed record AttachmentTextExtractionResult(bool Success, string Text, string? Note);
