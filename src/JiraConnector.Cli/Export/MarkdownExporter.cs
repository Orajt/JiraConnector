using System.Text;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace JiraConnector.Cli.Export;

/// <summary>
/// Exports a sanitized ExportBundle to output/YYYY-MM-DD/ matching docs/spec.md:
///   _redaction_report.md (aggregate stats only — ZERO raw PII)
///   _quarantine_images/Jira/&lt;KEY&gt;/&lt;file&gt;_REDACTED.&lt;ext&gt;
///   _quarantine_images/Confluence/&lt;ID&gt;_&lt;Slug&gt;/&lt;file&gt;_REDACTED.&lt;ext&gt;
///   ready_for_claude/_index.md
///   ready_for_claude/Jira/&lt;KEY&gt;/&lt;KEY&gt;_task.md, &lt;KEY&gt;_comments.md, images/
///   ready_for_claude/Confluence/&lt;ID&gt;_&lt;Slug&gt;/CONF-&lt;ID&gt;_page.md, CONF-&lt;ID&gt;_comments.md, images/
/// </summary>
public sealed class MarkdownExporter : IMarkdownExporter
{
    private const string RedactionReportFileName = "_redaction_report.md";
    private const string IndexFileName = "_index.md";
    private const string QuarantineAttachmentsFolderName = "_quarantine_attachments";

    private static readonly ISerializer YamlSerializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    private readonly IQuarantineService _quarantineService;
    private readonly ExportOptions _exportOptions;
    private readonly ILogger<MarkdownExporter> _logger;

    public MarkdownExporter(
        IQuarantineService quarantineService,
        IOptions<ExportOptions> exportOptions,
        ILogger<MarkdownExporter> logger)
    {
        _quarantineService = quarantineService;
        _exportOptions = exportOptions.Value;
        _logger = logger;
    }

    public async Task<string> ExportAsync(
        ExportBundle bundle,
        string? outputRootOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        var outputRoot = string.IsNullOrWhiteSpace(outputRootOverride)
            ? _exportOptions.OutputRootDirectory
            : outputRootOverride;

        var dateFolder = bundle.BundleDate.ToString("yyyy-MM-dd");
        var bundleDir = PathSanitizer.CombineSafe(outputRoot, dateFolder);
        var readyRoot = PathSanitizer.CombineSafe(bundleDir, QuarantineService.ReadyFolderName);
        var quarantineRoot = PathSanitizer.CombineSafe(bundleDir, QuarantineService.QuarantineFolderName);

        Directory.CreateDirectory(readyRoot);
        Directory.CreateDirectory(quarantineRoot);

        // Index redacted images by (Category, Folder, OriginalFileName) so Markdown can reference them accurately.
        var redactedImageLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in bundle.RedactedImages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            QuarantineEntry entry;
            if (_quarantineService is QuarantineService concreteQuarantine)
            {
                entry = await concreteQuarantine.SaveRedactedImageAsync(bundleDir, image, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                entry = await SaveRedactedImageFallbackAsync(bundleDir, image, cancellationToken)
                    .ConfigureAwait(false);
            }

            var safeOriginalName = PathSanitizer.SanitizeFileName(image.OriginalFileName);
            var lookupKey = BuildImageLookupKey(entry.SourceCategory, entry.SourceFolder, safeOriginalName);
            redactedImageLookup[lookupKey] = entry.FileName;
        }

        // Build safe folder map for Confluence pages to generate valid relative links.
        var confluenceFoldersByPageId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var confluencePagesByJiraKey = new Dictionary<string, List<ConfluencePageModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in bundle.Confluence.Pages)
        {
            var safePageId = PathSanitizer.SanitizeSegment(page.PageId, "page");
            var safeSlug = PathSanitizer.SanitizeSegment(page.Slug, "page");
            confluenceFoldersByPageId[page.PageId] = $"{safePageId}_{safeSlug}";

            foreach (var jiraKey in page.LinkedFromJiraKeys)
            {
                if (!confluencePagesByJiraKey.TryGetValue(jiraKey, out var list))
                {
                    list = [];
                    confluencePagesByJiraKey[jiraKey] = list;
                }

                list.Add(page);
            }
        }

        // Save downloaded Office/CSV attachments to _quarantine_attachments/ (outside ready_for_claude/)
        // without modifying them; Markdown reports show the read-only PII scan suggestion.
        var quarantinedAttachmentLookup = new Dictionary<string, (string SafeFileName, QuarantinedAttachmentResult Info)>(StringComparer.OrdinalIgnoreCase);
        if (bundle.QuarantinedAttachments.Count > 0)
        {
            var quarantineAttachmentsRoot = PathSanitizer.CombineSafe(bundleDir, QuarantineAttachmentsFolderName);
            Directory.CreateDirectory(quarantineAttachmentsRoot);

            foreach (var attachment in bundle.QuarantinedAttachments)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var category = string.Equals(attachment.SourceType, "Confluence", StringComparison.OrdinalIgnoreCase)
                    ? "Confluence"
                    : "Jira";

                var folder = category == "Confluence"
                    ? ResolveConfluenceFolder(attachment.SourceId, attachment.SourceSlug, confluenceFoldersByPageId)
                    : PathSanitizer.SanitizeSegment(attachment.SourceId, "ISSUE");

                var safeFileName = PathSanitizer.SanitizeFileName(attachment.FileName, "attachment");
                var targetDir = PathSanitizer.CombineSafe(quarantineAttachmentsRoot, category, folder);
                Directory.CreateDirectory(targetDir);

                var targetPath = PathSanitizer.CombineSafe(targetDir, safeFileName);
                await File.WriteAllBytesAsync(targetPath, attachment.Bytes, cancellationToken).ConfigureAwait(false);

                var lookupKey = BuildImageLookupKey(category, folder, safeFileName);
                quarantinedAttachmentLookup[lookupKey] = (safeFileName, attachment);
            }
        }

        var supportedExts = new HashSet<string>(
            (_exportOptions.SupportedImageExtensions ?? [".png", ".jpg", ".jpeg", ".webp"])
                .Select(ext => ext.StartsWith('.') ? ext : "." + ext),
            StringComparer.OrdinalIgnoreCase);

        // Export Jira issues.
        foreach (var issue in bundle.JiraIssues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ExportJiraIssueAsync(
                readyRoot,
                bundle.BundleDate,
                issue,
                confluencePagesByJiraKey,
                confluenceFoldersByPageId,
                redactedImageLookup,
                quarantinedAttachmentLookup,
                supportedExts,
                cancellationToken).ConfigureAwait(false);
        }

        // Export Confluence pages.
        foreach (var page in bundle.Confluence.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ExportConfluencePageAsync(
                readyRoot,
                bundle.BundleDate,
                page,
                confluenceFoldersByPageId,
                redactedImageLookup,
                quarantinedAttachmentLookup,
                supportedExts,
                cancellationToken).ConfigureAwait(false);
        }

        // Export _index.md
        var indexContent = BuildIndexMarkdown(bundle, confluenceFoldersByPageId);
        var indexPath = PathSanitizer.CombineSafe(readyRoot, IndexFileName);
        await File.WriteAllTextAsync(indexPath, indexContent, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        // Export _redaction_report.md (STRICTLY aggregated stats — ZERO raw PII)
        var reportContent = BuildRedactionReportMarkdown(bundle);
        var reportPath = PathSanitizer.CombineSafe(bundleDir, RedactionReportFileName);
        await File.WriteAllTextAsync(reportPath, reportContent, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Exported bundle {Date}: {JiraCount} Jira issue(s), {ConfluenceCount} Confluence page(s), {RedactedImages} redacted image(s), {QuarantinedAttachments} quarantined attachment(s).",
            dateFolder,
            bundle.JiraIssues.Count,
            bundle.Confluence.Pages.Count,
            bundle.RedactedImages.Count,
            bundle.QuarantinedAttachments.Count);

        return bundleDir;
    }

    private static async Task ExportJiraIssueAsync(
        string readyRoot,
        DateOnly bundleDate,
        JiraIssueModel issue,
        Dictionary<string, List<ConfluencePageModel>> confluencePagesByJiraKey,
        Dictionary<string, string> confluenceFoldersByPageId,
        Dictionary<string, string> redactedImageLookup,
        Dictionary<string, (string SafeFileName, QuarantinedAttachmentResult Info)> quarantinedAttachmentLookup,
        HashSet<string> supportedExts,
        CancellationToken cancellationToken)
    {
        var safeKey = PathSanitizer.SanitizeSegment(issue.Key, "ISSUE");
        var issueDir = PathSanitizer.CombineSafe(readyRoot, "Jira", safeKey);
        var imagesDir = PathSanitizer.CombineSafe(issueDir, QuarantineService.ImagesSubfolderName);
        Directory.CreateDirectory(imagesDir);

        var taskFileName = $"{safeKey}_task.md";
        var commentsFileName = $"{safeKey}_comments.md";

        confluencePagesByJiraKey.TryGetValue(issue.Key, out var linkedPages);
        linkedPages ??= [];

        var confluenceRelLinks = linkedPages
            .Select(p =>
            {
                var safePageId = PathSanitizer.SanitizeSegment(p.PageId, "page");
                var folder = confluenceFoldersByPageId[p.PageId];
                return $"../../Confluence/{folder}/CONF-{safePageId}_page.md";
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var taskFrontmatter = new Dictionary<string, object?>
        {
            ["type"] = "jira_issue",
            ["key"] = issue.Key,
            ["status"] = issue.Status,
            ["issue_type"] = issue.IssueType,
            ["priority"] = issue.Priority,
            ["reporter"] = issue.Reporter,
            ["bundle_date"] = bundleDate.ToString("yyyy-MM-dd"),
            ["created"] = issue.Created?.ToString("O"),
            ["updated"] = issue.Updated?.ToString("O"),
            ["comments_file"] = $"./{commentsFileName}",
            ["confluence_links"] = confluenceRelLinks
        };

        var sb = new StringBuilder();
        AppendFrontmatter(sb, taskFrontmatter);
        sb.AppendLine($"# {issue.Key}: {issue.Summary}");
        sb.AppendLine();
        sb.AppendLine($"- **Status:** {issue.Status}");
        sb.AppendLine($"- **Typ:** {issue.IssueType}");
        sb.AppendLine($"- **Priorytet:** {issue.Priority}");
        sb.AppendLine($"- **Zgłaszający:** {issue.Reporter}");
        sb.AppendLine($"- **Komentarze:** [{commentsFileName}](./{commentsFileName}) ({issue.Comments.Count})");
        sb.AppendLine();

        sb.AppendLine("## Opis");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(issue.Description) ? "_Brak opisu._" : issue.Description.Trim());
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(issue.AcceptanceCriteria))
        {
            sb.AppendLine("## Kryteria akceptacji");
            sb.AppendLine();
            sb.AppendLine(issue.AcceptanceCriteria.Trim());
            sb.AppendLine();
        }

        if (linkedPages.Count > 0)
        {
            sb.AppendLine("## Powiązane strony Confluence");
            sb.AppendLine();
            foreach (var page in linkedPages.OrderBy(p => p.Depth).ThenBy(p => p.PageId, StringComparer.Ordinal))
            {
                var safePageId = PathSanitizer.SanitizeSegment(page.PageId, "page");
                var folder = confluenceFoldersByPageId[page.PageId];
                sb.AppendLine($"- [L{page.Depth}] [CONF-{page.PageId}: {page.Title}](../../Confluence/{folder}/CONF-{safePageId}_page.md)");
            }

            sb.AppendLine();
        }

        if (issue.Attachments.Count > 0)
        {
            sb.AppendLine("## Załączniki");
            sb.AppendLine();
            foreach (var attachment in issue.Attachments)
            {
                var ext = Path.GetExtension(attachment.FileName);
                var safeOriginalName = PathSanitizer.SanitizeFileName(attachment.FileName);
                var key = BuildImageLookupKey("Jira", safeKey, safeOriginalName);
                if (!string.IsNullOrEmpty(ext) && supportedExts.Contains(ext))
                {
                    if (redactedImageLookup.TryGetValue(key, out var redactedFileName))
                    {
                        var quarantineRelPath = $"../../../{QuarantineService.QuarantineFolderName}/Jira/{safeKey}/{redactedFileName}";
                        sb.AppendLine($"- Obraz zredagowany (kwarantanna): [{redactedFileName}]({quarantineRelPath})");
                    }
                    else
                    {
                        sb.AppendLine($"- [Pominięto załącznik: {attachment.FileName} — sprawdź ręcznie]");
                    }
                }
                else if (quarantinedAttachmentLookup.TryGetValue(key, out var quarantined))
                {
                    var relPath = $"../../../{QuarantineAttachmentsFolderName}/Jira/{safeKey}/{quarantined.SafeFileName}";
                    sb.AppendLine(FormatQuarantinedAttachmentLine(attachment.FileName, relPath, quarantined.Info));
                }
                else
                {
                    sb.AppendLine($"- [Pominięto załącznik: {attachment.FileName} — sprawdź ręcznie]");
                }
            }

            sb.AppendLine();
        }

        var taskPath = PathSanitizer.CombineSafe(issueDir, taskFileName);
        await File.WriteAllTextAsync(taskPath, sb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        // Comments file
        var commentsFrontmatter = new Dictionary<string, object?>
        {
            ["type"] = "jira_comments",
            ["key"] = issue.Key,
            ["comment_count"] = issue.Comments.Count,
            ["task_file"] = $"./{taskFileName}"
        };

        var csb = new StringBuilder();
        AppendFrontmatter(csb, commentsFrontmatter);
        csb.AppendLine($"# Komentarze — {issue.Key}");
        csb.AppendLine();
        csb.AppendLine($"Powrót do zadania: [{taskFileName}](./{taskFileName})");
        csb.AppendLine();

        if (issue.Comments.Count == 0)
        {
            csb.AppendLine("_Brak komentarzy._");
        }
        else
        {
            for (var i = 0; i < issue.Comments.Count; i++)
            {
                var comment = issue.Comments[i];
                var timestamp = comment.Created?.ToString("yyyy-MM-dd HH:mm") ?? "brak daty";
                csb.AppendLine($"## Komentarz {i + 1} — {comment.Author} ({timestamp})");
                csb.AppendLine();
                csb.AppendLine(string.IsNullOrWhiteSpace(comment.Body) ? "_Pusty komentarz._" : comment.Body.Trim());
                csb.AppendLine();
            }
        }

        var commentsPath = PathSanitizer.CombineSafe(issueDir, commentsFileName);
        await File.WriteAllTextAsync(commentsPath, csb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExportConfluencePageAsync(
        string readyRoot,
        DateOnly bundleDate,
        ConfluencePageModel page,
        Dictionary<string, string> confluenceFoldersByPageId,
        Dictionary<string, string> redactedImageLookup,
        Dictionary<string, (string SafeFileName, QuarantinedAttachmentResult Info)> quarantinedAttachmentLookup,
        HashSet<string> supportedExts,
        CancellationToken cancellationToken)
    {
        var safePageId = PathSanitizer.SanitizeSegment(page.PageId, "page");
        var folder = confluenceFoldersByPageId[page.PageId];
        var pageDir = PathSanitizer.CombineSafe(readyRoot, "Confluence", folder);
        var imagesDir = PathSanitizer.CombineSafe(pageDir, QuarantineService.ImagesSubfolderName);
        Directory.CreateDirectory(imagesDir);

        var pageFileName = $"CONF-{safePageId}_page.md";
        var commentsFileName = $"CONF-{safePageId}_comments.md";

        var linkedJiraRelLinks = page.LinkedFromJiraKeys
            .Select(k =>
            {
                var safeKey = PathSanitizer.SanitizeSegment(k, "ISSUE");
                return $"../../Jira/{safeKey}/{safeKey}_task.md";
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pageFrontmatter = new Dictionary<string, object?>
        {
            ["type"] = "confluence_page",
            ["page_id"] = page.PageId,
            ["space_key"] = page.SpaceKey,
            ["depth"] = page.Depth,
            ["author"] = page.Author,
            ["bundle_date"] = bundleDate.ToString("yyyy-MM-dd"),
            ["last_updated"] = page.LastUpdated?.ToString("O"),
            ["linked_from_jira"] = linkedJiraRelLinks,
            ["comments_file"] = $"./{commentsFileName}"
        };

        var sb = new StringBuilder();
        AppendFrontmatter(sb, pageFrontmatter);
        sb.AppendLine($"# CONF-{page.PageId}: {page.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **Przestrzeń:** {page.SpaceKey}");
        sb.AppendLine($"- **Poziom:** L{page.Depth}");
        sb.AppendLine($"- **Autor:** {page.Author}");
        sb.AppendLine($"- **Komentarze:** [{commentsFileName}](./{commentsFileName}) ({page.Comments.Count})");
        sb.AppendLine();

        sb.AppendLine("## Treść");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(page.MarkdownBody) ? "_Brak treści._" : page.MarkdownBody.Trim());
        sb.AppendLine();

        if (page.LinkedFromJiraKeys.Count > 0)
        {
            sb.AppendLine("## Powiązane zadania Jira");
            sb.AppendLine();
            foreach (var jiraKey in page.LinkedFromJiraKeys.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var safeKey = PathSanitizer.SanitizeSegment(jiraKey, "ISSUE");
                sb.AppendLine($"- [{jiraKey}](../../Jira/{safeKey}/{safeKey}_task.md)");
            }

            sb.AppendLine();
        }

        if (page.LinkedPageIds.Count > 0)
        {
            var exportedLinks = page.LinkedPageIds
                .Where(id => confluenceFoldersByPageId.ContainsKey(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (exportedLinks.Count > 0)
            {
                sb.AppendLine("## Powiązane strony Confluence");
                sb.AppendLine();
                foreach (var targetId in exportedLinks)
                {
                    var safeTargetId = PathSanitizer.SanitizeSegment(targetId, "page");
                    var targetFolder = confluenceFoldersByPageId[targetId];
                    sb.AppendLine($"- [CONF-{targetId}](../{targetFolder}/CONF-{safeTargetId}_page.md)");
                }

                sb.AppendLine();
            }
        }

        if (page.Attachments.Count > 0)
        {
            sb.AppendLine("## Załączniki");
            sb.AppendLine();
            foreach (var attachment in page.Attachments)
            {
                var ext = Path.GetExtension(attachment.FileName);
                var safeOriginalName = PathSanitizer.SanitizeFileName(attachment.FileName);
                var key = BuildImageLookupKey("Confluence", folder, safeOriginalName);
                if (!string.IsNullOrEmpty(ext) && supportedExts.Contains(ext))
                {
                    if (redactedImageLookup.TryGetValue(key, out var redactedFileName))
                    {
                        var quarantineRelPath = $"../../../{QuarantineService.QuarantineFolderName}/Confluence/{folder}/{redactedFileName}";
                        sb.AppendLine($"- Obraz zredagowany (kwarantanna): [{redactedFileName}]({quarantineRelPath})");
                    }
                    else
                    {
                        sb.AppendLine($"- [Pominięto załącznik: {attachment.FileName} — sprawdź ręcznie]");
                    }
                }
                else if (quarantinedAttachmentLookup.TryGetValue(key, out var quarantined))
                {
                    var relPath = $"../../../{QuarantineAttachmentsFolderName}/Confluence/{folder}/{quarantined.SafeFileName}";
                    sb.AppendLine(FormatQuarantinedAttachmentLine(attachment.FileName, relPath, quarantined.Info));
                }
                else
                {
                    sb.AppendLine($"- [Pominięto załącznik: {attachment.FileName} — sprawdź ręcznie]");
                }
            }

            sb.AppendLine();
        }

        var pagePath = PathSanitizer.CombineSafe(pageDir, pageFileName);
        await File.WriteAllTextAsync(pagePath, sb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        // Comments file
        var commentsFrontmatter = new Dictionary<string, object?>
        {
            ["type"] = "confluence_comments",
            ["page_id"] = page.PageId,
            ["comment_count"] = page.Comments.Count,
            ["page_file"] = $"./{pageFileName}"
        };

        var csb = new StringBuilder();
        AppendFrontmatter(csb, commentsFrontmatter);
        csb.AppendLine($"# Komentarze — CONF-{page.PageId}");
        csb.AppendLine();
        csb.AppendLine($"Powrót do strony: [{pageFileName}](./{pageFileName})");
        csb.AppendLine();

        if (page.Comments.Count == 0)
        {
            csb.AppendLine("_Brak komentarzy._");
        }
        else
        {
            for (var i = 0; i < page.Comments.Count; i++)
            {
                var comment = page.Comments[i];
                var timestamp = comment.Created?.ToString("yyyy-MM-dd HH:mm") ?? "brak daty";
                csb.AppendLine($"## Komentarz {i + 1} — {comment.Author} ({timestamp})");
                csb.AppendLine();
                csb.AppendLine(string.IsNullOrWhiteSpace(comment.MarkdownBody) ? "_Pusty komentarz._" : comment.MarkdownBody.Trim());
                csb.AppendLine();
            }
        }

        var commentsPath = PathSanitizer.CombineSafe(pageDir, commentsFileName);
        await File.WriteAllTextAsync(commentsPath, csb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildIndexMarkdown(
        ExportBundle bundle,
        Dictionary<string, string> confluenceFoldersByPageId)
    {
        var frontmatter = new Dictionary<string, object?>
        {
            ["type"] = "refinement_index",
            ["bundle_date"] = bundle.BundleDate.ToString("yyyy-MM-dd"),
            ["jql"] = bundle.ExecutedJql,
            ["jira_count"] = bundle.JiraIssues.Count,
            ["confluence_count"] = bundle.Confluence.Pages.Count,
            ["redacted_images_count"] = bundle.RedactedImages.Count,
            ["quarantined_attachments_count"] = bundle.QuarantinedAttachments.Count
        };

        var sb = new StringBuilder();
        AppendFrontmatter(sb, frontmatter);
        sb.AppendLine($"# Paczka refinementowa — {bundle.BundleDate:yyyy-MM-dd}");
        sb.AppendLine();
        sb.AppendLine($"- **JQL:** `{bundle.ExecutedJql}`");
        sb.AppendLine($"- **Zadania Jira:** {bundle.JiraIssues.Count}");
        sb.AppendLine($"- **Strony Confluence (L1/L2):** {bundle.Confluence.Pages.Count}");
        sb.AppendLine($"- **Załączniki w kwarantannie (ręczna anonimizacja):** {bundle.QuarantinedAttachments.Count}");
        sb.AppendLine($"- **Raport redakcji:** [{RedactionReportFileName}](../{RedactionReportFileName})");
        sb.AppendLine();

        sb.AppendLine("## Zadania Jira");
        sb.AppendLine();
        if (bundle.JiraIssues.Count == 0)
        {
            sb.AppendLine("_Brak zadań w tej paczce._");
        }
        else
        {
            sb.AppendLine("| Klucz | Status | Typ | Priorytet | Tytuł | Zadanie | Komentarze |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
            foreach (var issue in bundle.JiraIssues)
            {
                var safeKey = PathSanitizer.SanitizeSegment(issue.Key, "ISSUE");
                var safeSummary = EscapeMarkdownTableCell(issue.Summary);
                sb.AppendLine($"| {issue.Key} | {EscapeMarkdownTableCell(issue.Status)} | {EscapeMarkdownTableCell(issue.IssueType)} | {EscapeMarkdownTableCell(issue.Priority)} | {safeSummary} | [task](./Jira/{safeKey}/{safeKey}_task.md) | [comments ({issue.Comments.Count})](./Jira/{safeKey}/{safeKey}_comments.md) |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Strony Confluence (L1 / L2)");
        sb.AppendLine();
        if (bundle.Confluence.Pages.Count == 0)
        {
            sb.AppendLine("_Brak stron Confluence w tej paczce._");
        }
        else
        {
            sb.AppendLine("| Page ID | Poziom | Przestrzeń | Tytuł | Strona | Komentarze |");
            sb.AppendLine("| :--- | :---: | :--- | :--- | :--- | :--- |");
            foreach (var page in bundle.Confluence.Pages.OrderBy(p => p.Depth).ThenBy(p => p.PageId, StringComparer.Ordinal))
            {
                var safePageId = PathSanitizer.SanitizeSegment(page.PageId, "page");
                var folder = confluenceFoldersByPageId[page.PageId];
                var safeTitle = EscapeMarkdownTableCell(page.Title);
                sb.AppendLine($"| {page.PageId} | L{page.Depth} | {EscapeMarkdownTableCell(page.SpaceKey)} | {safeTitle} | [page](./Confluence/{folder}/CONF-{safePageId}_page.md) | [comments ({page.Comments.Count})](./Confluence/{folder}/CONF-{safePageId}_comments.md) |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Statystyki Confluence");
        sb.AppendLine();
        sb.AppendLine($"- Deduplikowane trafienia (`pageId`): {bundle.Confluence.DeduplicatedHits}");
        sb.AppendLine($"- Linki poza zakresem (poziom >2): {bundle.Confluence.SkippedOutOfScopeLinks}");
        sb.AppendLine($"- Linki spoza dozwolonych przestrzeni: {bundle.Confluence.SkippedDisallowedSpaceLinks}");
        sb.AppendLine($"- Linki pominięte przez limit L2: {bundle.Confluence.SkippedL2LimitLinks}");

        AppendQuarantinedAttachmentsSection(sb, bundle.QuarantinedAttachments);

        return sb.ToString();
    }

    /// <summary>
    /// Builds _redaction_report.md containing ONLY aggregated statistics (layer, entity type, count, source ID, field name).
    /// SECURITY RULE (RODO): Must NEVER include raw PII values, original usernames, or text snippets.
    /// </summary>
    private static string BuildRedactionReportMarkdown(ExportBundle bundle)
    {
        var summary = bundle.RedactionSummary;
        var frontmatter = new Dictionary<string, object?>
        {
            ["type"] = "redaction_report",
            ["bundle_date"] = bundle.BundleDate.ToString("yyyy-MM-dd"),
            ["total_records"] = summary.Records.Count,
            ["pseudonymized_users"] = summary.PseudonymizedUsersCount,
            ["redacted_images"] = summary.RedactedImagesCount,
            ["quarantined_attachments"] = bundle.QuarantinedAttachments.Count,
            ["skipped_non_image_attachments"] = summary.SkippedNonImageAttachmentsCount,
            ["failed_image_redactions"] = summary.FailedImageRedactionsCount
        };

        var sb = new StringBuilder();
        AppendFrontmatter(sb, frontmatter);
        sb.AppendLine($"# Raport redakcji PII — {bundle.BundleDate:yyyy-MM-dd}");
        sb.AppendLine();
        sb.AppendLine("> Ten raport zawiera wyłącznie zagregowane statystyki (warstwa, typ encji, liczba zdarzeń, źródło/pole). Nie zawiera żadnych surowych danych osobowych.");
        sb.AppendLine();

        sb.AppendLine("## Podsumowanie ogólne");
        sb.AppendLine();
        sb.AppendLine($"- **Łączna liczba zdarzeń redakcji:** {summary.Records.Count}");
        sb.AppendLine($"- **Spseudonimizowani użytkownicy (Warstwa 1):** {summary.PseudonymizedUsersCount}");
        sb.AppendLine($"- **Zredagowane obrazy (Warstwa 4):** {summary.RedactedImagesCount}");
        sb.AppendLine($"- **Załączniki w kwarantannie (ręczna anonimizacja):** {bundle.QuarantinedAttachments.Count}");
        sb.AppendLine($"- **Pominięte załączniki nieobrazkowe:** {summary.SkippedNonImageAttachmentsCount}");
        sb.AppendLine($"- **Błędy redakcji obrazów:** {summary.FailedImageRedactionsCount}");
        sb.AppendLine($"- **Zadania Jira w paczce:** {bundle.JiraIssues.Count}");
        sb.AppendLine($"- **Strony Confluence w paczce:** {bundle.Confluence.Pages.Count}");
        sb.AppendLine();

        sb.AppendLine("## Statystyki wg warstwy");
        sb.AppendLine();
        sb.AppendLine("| Warstwa | Liczba zdarzeń |");
        sb.AppendLine("| :--- | ---: |");
        if (summary.CountsByLayer.Count == 0)
        {
            sb.AppendLine("| _(brak)_ | 0 |");
        }
        else
        {
            foreach (var (layer, count) in summary.CountsByLayer.OrderBy(kv => (int)kv.Key))
            {
                sb.AppendLine($"| {layer} | {count} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Statystyki wg typu encji");
        sb.AppendLine();
        sb.AppendLine("| Typ encji | Liczba zdarzeń |");
        sb.AppendLine("| :--- | ---: |");
        if (summary.CountsByEntityType.Count == 0)
        {
            sb.AppendLine("| _(brak)_ | 0 |");
        }
        else
        {
            foreach (var (entityType, count) in summary.CountsByEntityType.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"| {entityType} | {count} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Zestawienie wg źródła i pola");
        sb.AppendLine();
        sb.AppendLine("| Źródło | Pole | Warstwa | Typ encji | Liczba |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | ---: |");

        var grouped = summary.Records
            .GroupBy(r => (r.SourceId, r.FieldName, r.Layer, r.EntityType))
            .OrderBy(g => g.Key.SourceId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.FieldName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => (int)g.Key.Layer)
            .ThenBy(g => g.Key.EntityType, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (grouped.Count == 0)
        {
            sb.AppendLine("| _(brak)_ | — | — | — | 0 |");
        }
        else
        {
            foreach (var group in grouped)
            {
                sb.AppendLine($"| {EscapeMarkdownTableCell(group.Key.SourceId)} | {EscapeMarkdownTableCell(group.Key.FieldName)} | {group.Key.Layer} | {EscapeMarkdownTableCell(group.Key.EntityType)} | {group.Count()} |");
            }
        }

        AppendQuarantinedAttachmentsSection(sb, bundle.QuarantinedAttachments);

        return sb.ToString();
    }

    private static string FormatQuarantinedAttachmentLine(
        string displayFileName,
        string relativePath,
        QuarantinedAttachmentResult info)
    {
        return $"- [{displayFileName}]({relativePath}) — {FormatQuarantinedAttachmentStatus(displayFileName, info, forTable: false)}";
    }

    private static string FormatQuarantinedAttachmentStatus(
        string displayFileName,
        QuarantinedAttachmentResult info,
        bool forTable)
    {
        if (info.ContainsPii)
        {
            var categories = info.DetectedCategories.Count > 0
                ? string.Join(", ", info.DetectedCategories)
                : "PII";
            var text = $"sugestia: w pliku `{displayFileName}` występują dane do zanonimizowania ({info.DetectedPiiCount}: {categories})";
            return forTable ? text : $"**{text}**";
        }

        if (info.WasScanned)
        {
            return "zeskanowano, nie wykryto danych do zanonimizowania";
        }

        var note = string.IsNullOrWhiteSpace(info.ScanNote)
            ? "sprawdź ręcznie"
            : info.ScanNote;
        var unscannedText = $"nie przeskanowano ({note}) — sprawdź ręcznie";
        return forTable ? unscannedText : $"**{unscannedText}**";
    }

    private static void AppendQuarantinedAttachmentsSection(
        StringBuilder sb,
        IReadOnlyList<QuarantinedAttachmentResult> quarantinedAttachments)
    {
        if (quarantinedAttachments.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine("## Załączniki biurowe / CSV (skan PII — bez modyfikacji pliku)");
        sb.AppendLine();
        sb.AppendLine("| Źródło | Plik | Status |");
        sb.AppendLine("| :--- | :--- | :--- |");
        foreach (var attachment in quarantinedAttachments)
        {
            var sourceLabel = string.Equals(attachment.SourceType, "Confluence", StringComparison.OrdinalIgnoreCase)
                ? $"Confluence CONF-{attachment.SourceId}"
                : $"Jira {attachment.SourceId}";
            var safeFileName = PathSanitizer.SanitizeFileName(attachment.FileName, "attachment");
            var status = FormatQuarantinedAttachmentStatus(safeFileName, attachment, forTable: true);
            sb.AppendLine($"| {EscapeMarkdownTableCell(sourceLabel)} | {EscapeMarkdownTableCell(safeFileName)} | {EscapeMarkdownTableCell(status)} |");
        }
    }

    private static async Task<QuarantineEntry> SaveRedactedImageFallbackAsync(
        string bundleDirectory,
        RedactedImageResult image,
        CancellationToken cancellationToken)
    {
        var category = string.Equals(image.SourceCategory, "Confluence", StringComparison.OrdinalIgnoreCase)
            ? "Confluence"
            : "Jira";
        var folder = PathSanitizer.SanitizeSegment(image.SourceFolder, "unknown");
        var fileName = PathSanitizer.SanitizeFileName(image.RedactedFileName, "image_REDACTED.png");

        var quarantinePath = PathSanitizer.CombineSafe(bundleDirectory, QuarantineService.QuarantineFolderName, category, folder, fileName);
        var targetApprovedPath = PathSanitizer.CombineSafe(bundleDirectory, QuarantineService.ReadyFolderName, category, folder, QuarantineService.ImagesSubfolderName, fileName);

        var parentDir = Path.GetDirectoryName(quarantinePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await File.WriteAllBytesAsync(quarantinePath, image.RedactedBytes, cancellationToken).ConfigureAwait(false);
        return new QuarantineEntry(category, folder, fileName, quarantinePath, targetApprovedPath);
    }

    private static void AppendFrontmatter(StringBuilder sb, Dictionary<string, object?> data)
    {
        sb.AppendLine("---");
        sb.Append(YamlSerializer.Serialize(data));
        sb.AppendLine("---");
        sb.AppendLine();
    }

    private static string ResolveConfluenceFolder(
        string pageId,
        string? slug,
        Dictionary<string, string> confluenceFoldersByPageId)
    {
        if (confluenceFoldersByPageId.TryGetValue(pageId, out var existing))
        {
            return existing;
        }

        var safePageId = PathSanitizer.SanitizeSegment(pageId, "page");
        var safeSlug = PathSanitizer.SanitizeSegment(slug, "page");
        return $"{safePageId}_{safeSlug}";
    }

    private static string BuildImageLookupKey(string category, string folder, string fileName) =>
        $"{category}|{folder}|{fileName}";

    private static string EscapeMarkdownTableCell(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
