using System.Text;
using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// Unified Single Source of Truth 3-layer PII detection + Layer 4 OCR image redaction pipeline:
///  - Layer 1: Consistent metadata pseudonymization ([Użytkownik_1], ...)
///  - Layer 2: Deterministic [GeneratedRegex] + checksums (NEVER bypassed by allowlist.yaml)
///  - Layer 3: Presidio NLP (default entities PERSON, LOCATION; threshold 0.75; filtered by &lt;3 chars,
///             allowlist.yaml exact/regex/context spans, and protected placeholders)
///  - Layer 4: RAM-only OCR extract -> DetectPiiSpansAsync -> bounding box mapping -> apply-boxes PNG
/// Zero raw PII is ever logged or placed in RedactionRecord / RedactionSummary.
/// </summary>
public sealed partial class AnonymizerPipeline : IAnonymizerPipeline
{
    private const int MinLayer3TokenLength = 3;

    private readonly IPresidioClient _presidioClient;
    private readonly DeterministicRedactor _deterministicRedactor;
    private readonly CompiledAllowlist _allowlist;
    private readonly IJiraClient _jiraClient;
    private readonly IConfluenceClient _confluenceClient;
    private readonly PresidioOptions _presidioOptions;
    private readonly HashSet<string> _allowedPresidioEntities;
    private readonly HashSet<string> _supportedImageExtensions;
    private readonly long _maxAttachmentSizeBytes;
    private readonly ILogger<AnonymizerPipeline> _logger;

    public AnonymizerPipeline(
        IPresidioClient presidioClient,
        DeterministicRedactor deterministicRedactor,
        AllowlistLoader allowlistLoader,
        IJiraClient jiraClient,
        IConfluenceClient confluenceClient,
        IOptions<PresidioOptions> presidioOptions,
        IOptions<ExportOptions> exportOptions,
        ILogger<AnonymizerPipeline> logger)
        : this(
            presidioClient,
            deterministicRedactor,
            allowlistLoader.LoadFromFile(presidioOptions.Value.AllowlistPath),
            jiraClient,
            confluenceClient,
            presidioOptions,
            exportOptions,
            logger)
    {
    }

    public AnonymizerPipeline(
        IPresidioClient presidioClient,
        DeterministicRedactor deterministicRedactor,
        CompiledAllowlist allowlist,
        IJiraClient jiraClient,
        IConfluenceClient confluenceClient,
        IOptions<PresidioOptions> presidioOptions,
        IOptions<ExportOptions> exportOptions,
        ILogger<AnonymizerPipeline> logger)
    {
        _presidioClient = presidioClient;
        _deterministicRedactor = deterministicRedactor;
        _allowlist = allowlist;
        _jiraClient = jiraClient;
        _confluenceClient = confluenceClient;
        _presidioOptions = presidioOptions.Value;
        _allowedPresidioEntities = new HashSet<string>(
            _presidioOptions.Entities is { Count: > 0 } ? _presidioOptions.Entities : ["PERSON", "LOCATION"],
            StringComparer.OrdinalIgnoreCase);
        _maxAttachmentSizeBytes = exportOptions.Value.MaxAttachmentSizeBytes;
        _supportedImageExtensions = new HashSet<string>(
            (exportOptions.Value.SupportedImageExtensions ?? [".png", ".jpg", ".jpeg", ".webp"])
                .Select(ext => ext.StartsWith('.') ? ext : "." + ext),
            StringComparer.OrdinalIgnoreCase);
        _logger = logger;
    }

    public async Task<ExportBundle> SanitizeBundleAsync(
        IReadOnlyList<JiraIssueModel> rawIssues,
        ConfluenceFetchResult rawConfluence,
        string executedJql,
        DateOnly bundleDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawIssues);
        ArgumentNullException.ThrowIfNull(rawConfluence);

        var pseudonymizer = new MetadataPseudonymizer();
        var summary = new RedactionSummary();
        var sanitizedIssues = new List<JiraIssueModel>(rawIssues.Count);
        var sanitizedPages = new List<ConfluencePageModel>(rawConfluence.Pages.Count);
        var redactedImages = new List<RedactedImageResult>();
        var quarantinedAttachments = new List<QuarantinedAttachmentResult>();

        foreach (var issue in rawIssues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sanitizedIssue = await SanitizeJiraIssueAsync(issue, pseudonymizer, summary, redactedImages, quarantinedAttachments, cancellationToken)
                .ConfigureAwait(false);
            sanitizedIssues.Add(sanitizedIssue);
        }

        foreach (var page in rawConfluence.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sanitizedPage = await SanitizeConfluencePageAsync(page, pseudonymizer, summary, redactedImages, quarantinedAttachments, cancellationToken)
                .ConfigureAwait(false);
            sanitizedPages.Add(sanitizedPage);
        }

        summary.PseudonymizedUsersCount = pseudonymizer.PseudonymizedCount;

        var sanitizedConfluence = new ConfluenceFetchResult
        {
            Pages = sanitizedPages,
            DeduplicatedHits = rawConfluence.DeduplicatedHits,
            SkippedOutOfScopeLinks = rawConfluence.SkippedOutOfScopeLinks,
            SkippedDisallowedSpaceLinks = rawConfluence.SkippedDisallowedSpaceLinks,
            SkippedL2LimitLinks = rawConfluence.SkippedL2LimitLinks
        };

        _logger.LogInformation(
            "Sanitized bundle: {IssueCount} Jira issue(s), {PageCount} Confluence page(s), {UserCount} pseudonymized user(s), {RedactionCount} redaction record(s).",
            sanitizedIssues.Count,
            sanitizedPages.Count,
            summary.PseudonymizedUsersCount,
            summary.Records.Count);

        return new ExportBundle
        {
            BundleDate = bundleDate,
            ExecutedJql = executedJql,
            JiraIssues = sanitizedIssues,
            Confluence = sanitizedConfluence,
            RedactedImages = redactedImages,
            QuarantinedAttachments = quarantinedAttachments,
            RedactionSummary = summary
        };
    }

    public async Task<string> AnonymizeTextAsync(
        string text,
        string sourceId,
        string fieldName,
        RedactionSummary summary,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        ArgumentNullException.ThrowIfNull(summary);

        var spans = await DetectPiiSpansAsync(text, sourceId, fieldName, summary.Records, cancellationToken)
            .ConfigureAwait(false);
        return ApplySpanReplacementsRightToLeft(text, spans);
    }

    /// <summary>
    /// Single Source of Truth PII span detector shared by both text anonymization and OCR image redaction.
    /// Layer 2 (deterministic regex + checksums) always runs without allowlist and takes priority over Layer 3.
    /// Layer 3 (Presidio NLP) applies entity allowlist (default PERSON, LOCATION), ScoreThreshold,
    /// minimum length &gt;= 3 chars, protected placeholder filtering, and exact/regex/context allowlist checks.
    /// </summary>
    public async Task<IReadOnlyList<PiiSpan>> DetectPiiSpansAsync(
        string text,
        string sourceId,
        string fieldName,
        ICollection<RedactionRecord> records,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        ArgumentNullException.ThrowIfNull(records);

        // Layer 2: Deterministic regex + checksums. NEVER filtered by allowlist.yaml.
        var layer2Spans = _deterministicRedactor.DetectSpans(text);

        // Layer 3: Local Presidio NLP. Filtered by entity list, threshold, min length, placeholders, and allowlist.
        var rawMatches = await _presidioClient.AnalyzeTextAsync(text, cancellationToken).ConfigureAwait(false);
        var layer3Candidates = new List<PresidioEntityMatch>();

        if (rawMatches.Count > 0)
        {
            var protectedSpans = FindProtectedPlaceholderSpans(text);
            var allowedContextSpans = _allowlist.FindAllowedSpans(text);

            foreach (var match in rawMatches)
            {
                if (match.Start < 0 || match.End <= match.Start || match.End > text.Length)
                {
                    continue;
                }

                if (!_allowedPresidioEntities.Contains(match.EntityType))
                {
                    continue;
                }

                if (match.Score < _presidioOptions.ScoreThreshold)
                {
                    continue;
                }

                var trimmedSpan = text[match.Start..match.End].Trim();
                if (trimmedSpan.Length < MinLayer3TokenLength)
                {
                    continue;
                }

                if (OverlapsAnyTuple(match.Start, match.End, protectedSpans))
                {
                    continue;
                }

                // Layer 2 always has priority over Layer 3.
                if (OverlapsAnySpan(match.Start, match.End, layer2Spans))
                {
                    continue;
                }

                // Allowlist applies to exact matches, full-span regexes, AND surrounding context spans
                // (e.g. "Olsztynie" inside "Urząd Skarbowy w Olsztynie").
                if (_allowlist.IsSpanAllowed(text, match.Start, match.End, allowedContextSpans))
                {
                    continue;
                }

                layer3Candidates.Add(match);
            }
        }

        var resolvedLayer3 = ResolveOverlaps(layer3Candidates);

        var combined = new List<PiiSpan>(layer2Spans.Count + resolvedLayer3.Count);
        combined.AddRange(layer2Spans);
        foreach (var match in resolvedLayer3)
        {
            combined.Add(new PiiSpan(
                Start: match.Start,
                End: match.End,
                Layer: RedactionLayer.Layer3PresidioNlp,
                EntityType: match.EntityType,
                Replacement: MapEntityToPlaceholder(match.EntityType),
                Score: match.Score));
        }

        combined.Sort((a, b) => a.Start.CompareTo(b.Start));

        foreach (var span in combined)
        {
            records.Add(new RedactionRecord(
                span.Layer,
                span.EntityType,
                sourceId,
                fieldName,
                span.Score));
        }

        return combined;
    }

    /// <summary>
    /// Maps detected PII character spans onto intersecting OCR word bounding boxes.
    /// Intersection condition: word.End &gt; span.Start &amp;&amp; word.Start &lt; span.End.
    /// </summary>
    public static List<BoundingBox> MapSpansToBoundingBoxes(
        IReadOnlyList<PiiSpan> spans,
        IReadOnlyList<OcrWordBox> words)
    {
        if (spans.Count == 0 || words.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<BoundingBox>();
        var boxes = new List<BoundingBox>();

        foreach (var span in spans)
        {
            foreach (var word in words)
            {
                if (word.End <= word.Start || word.Width <= 0 || word.Height <= 0)
                {
                    continue;
                }

                if (word.End > span.Start && word.Start < span.End)
                {
                    var box = new BoundingBox(word.X, word.Y, word.Width, word.Height);
                    if (seen.Add(box))
                    {
                        boxes.Add(box);
                    }
                }
            }
        }

        return boxes;
    }

    /// <summary>
    /// Resolves overlapping entity spans by preferring higher score; tie-breaker is longer span.
    /// </summary>
    public static List<PresidioEntityMatch> ResolveOverlaps(IReadOnlyList<PresidioEntityMatch> matches)
    {
        if (matches.Count <= 1)
        {
            return [.. matches];
        }

        var ordered = matches
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.End - m.Start)
            .ThenBy(m => m.Start)
            .ToList();

        var accepted = new List<PresidioEntityMatch>(ordered.Count);
        foreach (var candidate in ordered)
        {
            var overlaps = false;
            foreach (var existing in accepted)
            {
                if (candidate.Start < existing.End && candidate.End > existing.Start)
                {
                    overlaps = true;
                    break;
                }
            }

            if (!overlaps)
            {
                accepted.Add(candidate);
            }
        }

        return accepted;
    }

    /// <summary>
    /// Applies non-overlapping PiiSpan replacements from end to start (right-to-left) so offsets remain valid.
    /// </summary>
    public static string ApplySpanReplacementsRightToLeft(
        string text,
        IReadOnlyList<PiiSpan> nonOverlappingSpans)
    {
        if (nonOverlappingSpans.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text);
        for (var i = nonOverlappingSpans.Count - 1; i >= 0; i--)
        {
            var span = nonOverlappingSpans[i];
            sb.Remove(span.Start, span.End - span.Start);
            sb.Insert(span.Start, span.Replacement);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Applies non-overlapping entity replacements from end to start (right-to-left) so offsets remain valid.
    /// Records only metadata (layer, entity type, sourceId, fieldName, score) — never raw matched PII.
    /// </summary>
    public static string ApplyReplacementsRightToLeft(
        string text,
        IReadOnlyList<PresidioEntityMatch> nonOverlappingMatches,
        string sourceId,
        string fieldName,
        RedactionSummary summary)
    {
        if (nonOverlappingMatches.Count == 0)
        {
            return text;
        }

        var descending = nonOverlappingMatches
            .OrderByDescending(m => m.Start)
            .ToList();

        var sb = new StringBuilder(text);
        foreach (var match in descending)
        {
            var placeholder = MapEntityToPlaceholder(match.EntityType);
            sb.Remove(match.Start, match.End - match.Start);
            sb.Insert(match.Start, placeholder);

            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer3PresidioNlp,
                match.EntityType,
                sourceId,
                fieldName,
                match.Score));
        }

        return sb.ToString();
    }

    private async Task<JiraIssueModel> SanitizeJiraIssueAsync(
        JiraIssueModel issue,
        MetadataPseudonymizer pseudonymizer,
        RedactionSummary summary,
        List<RedactedImageResult> redactedImages,
        List<QuarantinedAttachmentResult> quarantinedAttachments,
        CancellationToken cancellationToken)
    {
        var reporter = PseudonymizeWithAudit(issue.Reporter, pseudonymizer, issue.Key, "Reporter", summary);
        var sanitizedSummary = await AnonymizeTextAsync(issue.Summary, issue.Key, "Summary", summary, cancellationToken).ConfigureAwait(false);
        var sanitizedDescription = await AnonymizeTextAsync(issue.Description, issue.Key, "Description", summary, cancellationToken).ConfigureAwait(false);
        var sanitizedAc = issue.AcceptanceCriteria is null
            ? null
            : await AnonymizeTextAsync(issue.AcceptanceCriteria, issue.Key, "AcceptanceCriteria", summary, cancellationToken).ConfigureAwait(false);

        var sanitizedComments = new List<JiraCommentModel>(issue.Comments.Count);
        foreach (var comment in issue.Comments)
        {
            var author = PseudonymizeWithAudit(comment.Author, pseudonymizer, issue.Key, "Comment.Author", summary);
            var body = await AnonymizeTextAsync(comment.Body, issue.Key, "Comment.Body", summary, cancellationToken).ConfigureAwait(false);
            sanitizedComments.Add(new JiraCommentModel
            {
                Id = comment.Id,
                Author = author,
                Body = body,
                Created = comment.Created,
                Updated = comment.Updated
            });
        }

        var sanitizedLinks = new List<JiraRemoteLinkModel>(issue.RemoteLinks.Count);
        foreach (var link in issue.RemoteLinks)
        {
            var title = await AnonymizeTextAsync(link.Title, issue.Key, "RemoteLink.Title", summary, cancellationToken).ConfigureAwait(false);
            sanitizedLinks.Add(new JiraRemoteLinkModel
            {
                Id = link.Id,
                Title = title,
                Url = link.Url,
                Relationship = link.Relationship,
                ApplicationType = link.ApplicationType
            });
        }

        foreach (var attachment in issue.Attachments)
        {
            await ProcessAttachmentAsync(
                sourceCategory: "Jira",
                sourceId: issue.Key,
                sourceSlug: null,
                sourceFolder: issue.Key,
                fileName: attachment.FileName,
                downloadUrl: attachment.ContentUrl,
                sizeBytes: attachment.SizeBytes,
                downloadFunc: _jiraClient.DownloadAttachmentToMemoryAsync,
                summary: summary,
                redactedImages: redactedImages,
                quarantinedAttachments: quarantinedAttachments,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new JiraIssueModel
        {
            Key = issue.Key,
            Id = issue.Id,
            Summary = sanitizedSummary,
            Description = sanitizedDescription,
            AcceptanceCriteria = sanitizedAc,
            Status = issue.Status,
            IssueType = issue.IssueType,
            Priority = issue.Priority,
            Reporter = reporter,
            Created = issue.Created,
            Updated = issue.Updated,
            Comments = sanitizedComments,
            Attachments = [.. issue.Attachments],
            RemoteLinks = sanitizedLinks
        };
    }

    private async Task<ConfluencePageModel> SanitizeConfluencePageAsync(
        ConfluencePageModel page,
        MetadataPseudonymizer pseudonymizer,
        RedactionSummary summary,
        List<RedactedImageResult> redactedImages,
        List<QuarantinedAttachmentResult> quarantinedAttachments,
        CancellationToken cancellationToken)
    {
        var sourceId = $"CONF-{page.PageId}";
        var sourceFolder = $"{page.PageId}_{page.Slug}";

        var author = PseudonymizeWithAudit(page.Author, pseudonymizer, sourceId, "Author", summary);
        var title = await AnonymizeTextAsync(page.Title, sourceId, "Title", summary, cancellationToken).ConfigureAwait(false);
        var markdownBody = await AnonymizeTextAsync(page.MarkdownBody, sourceId, "MarkdownBody", summary, cancellationToken).ConfigureAwait(false);

        var sanitizedComments = new List<ConfluenceCommentModel>(page.Comments.Count);
        foreach (var comment in page.Comments)
        {
            var commentAuthor = PseudonymizeWithAudit(comment.Author, pseudonymizer, sourceId, "Comment.Author", summary);
            var commentBody = await AnonymizeTextAsync(comment.MarkdownBody, sourceId, "Comment.MarkdownBody", summary, cancellationToken).ConfigureAwait(false);
            sanitizedComments.Add(new ConfluenceCommentModel
            {
                Id = comment.Id,
                Author = commentAuthor,
                MarkdownBody = commentBody,
                Created = comment.Created
            });
        }

        foreach (var attachment in page.Attachments)
        {
            await ProcessAttachmentAsync(
                sourceCategory: "Confluence",
                sourceId: sourceId,
                sourceSlug: page.Slug,
                sourceFolder: sourceFolder,
                fileName: attachment.FileName,
                downloadUrl: attachment.DownloadUrl,
                sizeBytes: attachment.SizeBytes,
                downloadFunc: _confluenceClient.DownloadAttachmentToMemoryAsync,
                summary: summary,
                redactedImages: redactedImages,
                quarantinedAttachments: quarantinedAttachments,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new ConfluencePageModel
        {
            PageId = page.PageId,
            SpaceKey = page.SpaceKey,
            Title = title,
            Slug = page.Slug,
            Depth = page.Depth,
            SourceUrl = page.SourceUrl,
            Author = author,
            LastUpdated = page.LastUpdated,
            MarkdownBody = markdownBody,
            LinkedFromJiraKeys = [.. page.LinkedFromJiraKeys],
            LinkedPageIds = [.. page.LinkedPageIds],
            Comments = sanitizedComments,
            Attachments = [.. page.Attachments]
        };
    }

    private async Task ProcessAttachmentAsync(
        string sourceCategory,
        string sourceId,
        string? sourceSlug,
        string sourceFolder,
        string fileName,
        string downloadUrl,
        long sizeBytes,
        Func<string, CancellationToken, Task<byte[]>> downloadFunc,
        RedactionSummary summary,
        List<RedactedImageResult> redactedImages,
        List<QuarantinedAttachmentResult> quarantinedAttachments,
        CancellationToken cancellationToken)
    {
        if (QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv(fileName))
        {
            await ProcessQuarantinedDocumentAsync(
                sourceCategory,
                sourceId,
                sourceSlug,
                fileName,
                downloadUrl,
                sizeBytes,
                downloadFunc,
                summary,
                quarantinedAttachments,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext) || !_supportedImageExtensions.Contains(ext))
        {
            summary.SkippedNonImageAttachmentsCount++;
            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer4ImageOcr,
                "SKIPPED_ATTACHMENT",
                sourceId,
                "Attachment"));
            return;
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            summary.FailedImageRedactionsCount++;
            _logger.LogWarning("Skipping image attachment for {SourceId}: missing download URL.", sourceId);
            return;
        }

        if (_maxAttachmentSizeBytes > 0 && sizeBytes > _maxAttachmentSizeBytes)
        {
            summary.FailedImageRedactionsCount++;
            _logger.LogWarning("Skipping image attachment for {SourceId}: size {SizeBytes} exceeds limit {LimitBytes}.", sourceId, sizeBytes, _maxAttachmentSizeBytes);
            return;
        }

        try
        {
            // Strictly RAM-only download and redaction: raw bytes are never persisted to disk.
            var rawBytes = await downloadFunc(downloadUrl, cancellationToken).ConfigureAwait(false);
            if (_maxAttachmentSizeBytes > 0 && rawBytes.LongLength > _maxAttachmentSizeBytes)
            {
                summary.FailedImageRedactionsCount++;
                _logger.LogWarning("Skipping downloaded image for {SourceId}: payload exceeds size limit.", sourceId);
                return;
            }

            var ocrResult = await _presidioClient.ExtractOcrAsync(rawBytes, fileName, cancellationToken).ConfigureAwait(false);

            var tempSpanRecords = new List<RedactionRecord>();
            var detectedSpans = string.IsNullOrWhiteSpace(ocrResult.Text) || ocrResult.Words.Count == 0
                ? []
                : await DetectPiiSpansAsync(ocrResult.Text, sourceId, "Image.Ocr", tempSpanRecords, cancellationToken)
                    .ConfigureAwait(false);

            var boxes = MapSpansToBoundingBoxes(detectedSpans, ocrResult.Words);
            if (boxes.Count == 0)
            {
                // Clean image: return untouched bytes with zero redactions and zero IMAGE_OCR records.
                redactedImages.Add(new RedactedImageResult
                {
                    SourceCategory = sourceCategory,
                    SourceFolder = sourceFolder,
                    OriginalFileName = fileName,
                    RedactedFileName = BuildRedactedFileName(fileName),
                    RedactedBytes = rawBytes
                });
                return;
            }

            var padding = _presidioOptions.OcrPaddingPx >= 0 ? _presidioOptions.OcrPaddingPx : 3;
            var redactedBytes = await _presidioClient
                .ApplyRedactionBoxesAsync(rawBytes, fileName, boxes, padding, cancellationToken)
                .ConfigureAwait(false);

            redactedImages.Add(new RedactedImageResult
            {
                SourceCategory = sourceCategory,
                SourceFolder = sourceFolder,
                OriginalFileName = fileName,
                RedactedFileName = BuildRedactedFileName(fileName, forcePng: true),
                RedactedBytes = redactedBytes
            });

            // Record exact count and categories of entities redacted on the image (zero raw PII, no double-counting).
            foreach (var span in detectedSpans)
            {
                var hasBox = ocrResult.Words.Any(w =>
                    w.End > w.Start && w.Width > 0 && w.Height > 0 && w.End > span.Start && w.Start < span.End);
                if (hasBox)
                {
                    summary.Records.Add(new RedactionRecord(
                        RedactionLayer.Layer4ImageOcr,
                        span.EntityType,
                        sourceId,
                        "Image.Ocr",
                        span.Score));
                }
            }

            summary.RedactedImagesCount++;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            summary.FailedImageRedactionsCount++;
            _logger.LogWarning(
                "Image redaction failed for {SourceId} ({ErrorType}). Raw image was discarded from memory.",
                sourceId,
                ex.GetType().Name);
        }
    }

    private async Task ProcessQuarantinedDocumentAsync(
        string sourceCategory,
        string sourceId,
        string? sourceSlug,
        string fileName,
        string downloadUrl,
        long sizeBytes,
        Func<string, CancellationToken, Task<byte[]>> downloadFunc,
        RedactionSummary summary,
        List<QuarantinedAttachmentResult> quarantinedAttachments,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            summary.SkippedNonImageAttachmentsCount++;
            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer4ImageOcr,
                "SKIPPED_ATTACHMENT",
                sourceId,
                "Attachment"));
            _logger.LogWarning("Skipping Office/CSV attachment for {SourceId}: missing download URL.", sourceId);
            return;
        }

        if (_maxAttachmentSizeBytes > 0 && sizeBytes > _maxAttachmentSizeBytes)
        {
            summary.SkippedNonImageAttachmentsCount++;
            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer4ImageOcr,
                "SKIPPED_ATTACHMENT",
                sourceId,
                "Attachment"));
            _logger.LogWarning(
                "Skipping Office/CSV attachment for {SourceId}: size {SizeBytes} exceeds limit {LimitBytes}.",
                sourceId,
                sizeBytes,
                _maxAttachmentSizeBytes);
            return;
        }

        try
        {
            var rawBytes = await downloadFunc(downloadUrl, cancellationToken).ConfigureAwait(false);
            if (_maxAttachmentSizeBytes > 0 && rawBytes.LongLength > _maxAttachmentSizeBytes)
            {
                summary.SkippedNonImageAttachmentsCount++;
                summary.Records.Add(new RedactionRecord(
                    RedactionLayer.Layer4ImageOcr,
                    "SKIPPED_ATTACHMENT",
                    sourceId,
                    "Attachment"));
                _logger.LogWarning(
                    "Skipping downloaded Office/CSV attachment for {SourceId}: payload exceeds size limit.",
                    sourceId);
                return;
            }

            // Strip "CONF-" prefix for Confluence SourceId so folder resolves consistently with page folder.
            var normalizedSourceId = string.Equals(sourceCategory, "Confluence", StringComparison.OrdinalIgnoreCase)
                && sourceId.StartsWith("CONF-", StringComparison.OrdinalIgnoreCase)
                ? sourceId[5..]
                : sourceId;

            // Read-only PII scan in RAM (never modifies the file, never logs raw content or PII values).
            var extraction = AttachmentPiiScanner.ExtractText(rawBytes, fileName);
            if (extraction.Success)
            {
                var tempScanRecords = new List<RedactionRecord>();
                var detectedSpans = string.IsNullOrWhiteSpace(extraction.Text)
                    ? []
                    : await DetectPiiSpansAsync(
                            extraction.Text,
                            sourceId,
                            "Attachment.Scan",
                            tempScanRecords,
                            cancellationToken)
                        .ConfigureAwait(false);

                var categories = detectedSpans
                    .Select(s => s.EntityType)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                quarantinedAttachments.Add(new QuarantinedAttachmentResult
                {
                    SourceType = sourceCategory,
                    SourceId = normalizedSourceId,
                    SourceSlug = sourceSlug,
                    FileName = fileName,
                    Bytes = rawBytes,
                    WasScanned = true,
                    DetectedPiiCount = detectedSpans.Count,
                    DetectedCategories = categories
                });

                if (detectedSpans.Count > 0)
                {
                    summary.Records.Add(new RedactionRecord(
                        RedactionLayer.Layer4ImageOcr,
                        "MANUAL_ANONYMIZATION_REQUIRED",
                        sourceId,
                        "Attachment",
                        1.0));
                }
            }
            else
            {
                quarantinedAttachments.Add(new QuarantinedAttachmentResult
                {
                    SourceType = sourceCategory,
                    SourceId = normalizedSourceId,
                    SourceSlug = sourceSlug,
                    FileName = fileName,
                    Bytes = rawBytes,
                    WasScanned = false,
                    ScanNote = extraction.Note
                });

                summary.Records.Add(new RedactionRecord(
                    RedactionLayer.Layer4ImageOcr,
                    "MANUAL_ANONYMIZATION_REQUIRED",
                    sourceId,
                    "Attachment",
                    1.0));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            summary.SkippedNonImageAttachmentsCount++;
            summary.Records.Add(new RedactionRecord(
                RedactionLayer.Layer4ImageOcr,
                "SKIPPED_ATTACHMENT",
                sourceId,
                "Attachment"));
            _logger.LogWarning(
                "Download failed for Office/CSV attachment in {SourceId} ({ErrorType}).",
                sourceId,
                ex.GetType().Name);
        }
    }

    private static string PseudonymizeWithAudit(
        string rawIdentity,
        MetadataPseudonymizer pseudonymizer,
        string sourceId,
        string fieldName,
        RedactionSummary summary)
    {
        if (string.IsNullOrWhiteSpace(rawIdentity))
        {
            return string.Empty;
        }

        var pseudonym = pseudonymizer.Pseudonymize(rawIdentity);
        summary.Records.Add(new RedactionRecord(
            RedactionLayer.Layer1Metadata,
            "USER",
            sourceId,
            fieldName));
        return pseudonym;
    }

    private static string MapEntityToPlaceholder(string entityType)
    {
        return entityType.ToUpperInvariant() switch
        {
            "PL_PESEL" => "[PESEL]",
            "PERSON" => "[PERSON]",
            "LOCATION" => "[LOCATION]",
            "NRP" => "[NRP]",
            var other => $"[{other}]"
        };
    }

    private static string BuildRedactedFileName(string originalFileName, bool forcePng = false)
    {
        var safeName = Path.GetFileName(originalFileName);
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var extension = forcePng ? ".png" : Path.GetExtension(safeName);
        return $"{baseName}_REDACTED{extension}";
    }

    private static List<(int Start, int End)> FindProtectedPlaceholderSpans(string text)
    {
        var matches = ExistingPlaceholderRegex().Matches(text);
        if (matches.Count == 0)
        {
            return [];
        }

        var spans = new List<(int Start, int End)>(matches.Count);
        foreach (Match match in matches)
        {
            spans.Add((match.Index, match.Index + match.Length));
        }

        return spans;
    }

    private static bool OverlapsAnyTuple(int start, int end, List<(int Start, int End)> spans)
    {
        foreach (var (sStart, sEnd) in spans)
        {
            if (start < sEnd && end > sStart)
            {
                return true;
            }
        }

        return false;
    }

    private static bool OverlapsAnySpan(int start, int end, IReadOnlyList<PiiSpan> spans)
    {
        foreach (var existing in spans)
        {
            if (start < existing.End && end > existing.Start)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(
        @"\[(?:PESEL|NIP|REGON|IBAN|DOWOD_OSOBISTY|TELEFON|EMAIL|ADRES|PERSON|LOCATION|NRP|Użytkownik_\d+|Link poza zakresem eksportu[^\]]*|Pominięto załącznik:[^\]]*)\]",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExistingPlaceholderRegex();
}
