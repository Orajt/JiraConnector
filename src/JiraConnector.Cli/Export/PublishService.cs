using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;
using Microsoft.Extensions.Logging;

namespace JiraConnector.Cli.Export;

/// <summary>
/// Publishes refined Markdown back to Jira (Wiki Markup) after hard PlaceholderScanner gating.
/// Supports --dry-run (preview only, zero API calls) and archives published files to published/.
/// </summary>
public sealed partial class PublishService : IPublishService
{
    public const string PublishedFolderName = "published";

    private readonly IPlaceholderScanner _placeholderScanner;
    private readonly IWikiMarkupConverter _wikiMarkupConverter;
    private readonly IJiraClient _jiraClient;
    private readonly ILogger<PublishService> _logger;

    public PublishService(
        IPlaceholderScanner placeholderScanner,
        IWikiMarkupConverter wikiMarkupConverter,
        IJiraClient jiraClient,
        ILogger<PublishService> logger)
    {
        _placeholderScanner = placeholderScanner;
        _wikiMarkupConverter = wikiMarkupConverter;
        _jiraClient = jiraClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PublishResult>> PublishAsync(
        string inputPath,
        string bundleDirectory,
        bool dryRun,
        bool asComment = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);

        var targetFiles = ResolveMarkdownFiles(inputPath);
        if (targetFiles.Count == 0)
        {
            return [];
        }

        var results = new List<PublishResult>(targetFiles.Count);
        foreach (var filePath in targetFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ProcessSingleFileAsync(filePath, bundleDirectory, dryRun, asComment, cancellationToken)
                .ConfigureAwait(false);
            results.Add(result);
        }

        return results;
    }

    private async Task<PublishResult> ProcessSingleFileAsync(
        string filePath,
        string bundleDirectory,
        bool dryRun,
        bool asComment,
        CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        var (frontmatter, body, bodyLineOffset) = SplitFrontmatter(content);
        var jiraKey = ExtractJiraKey(frontmatter, filePath);

        if (string.IsNullOrWhiteSpace(jiraKey))
        {
            return new PublishResult
            {
                JiraKey = "UNKNOWN",
                SourceFilePath = filePath,
                IsDryRun = dryRun,
                Succeeded = false,
                ErrorMessage = "Could not determine Jira issue key from YAML frontmatter ('key:') or file path."
            };
        }

        // Hard gate: scan body only (excluding YAML frontmatter) for unresolved placeholders,
        // preserving exact source-file line numbers via bodyLineOffset.
        var violations = _placeholderScanner.ScanText(body, filePath)
            .Select(v => v with { LineNumber = v.LineNumber + bodyLineOffset })
            .ToList();
        if (violations.Count > 0)
        {
            _logger.LogWarning(
                "Publish BLOCKED for {JiraKey}: detected {ViolationCount} unresolved placeholder(s) in {FileName}.",
                jiraKey,
                violations.Count,
                Path.GetFileName(filePath));

            return new PublishResult
            {
                JiraKey = jiraKey,
                SourceFilePath = filePath,
                IsDryRun = dryRun,
                Succeeded = false,
                Violations = [.. violations],
                ErrorMessage = $"Blocked: found {violations.Count} unresolved placeholder(s)."
            };
        }

        var wikiMarkup = _wikiMarkupConverter.ConvertMarkdownToJiraWiki(body);

        if (dryRun)
        {
            _logger.LogInformation(
                "Dry-run completed for {JiraKey} ({Mode}, {Length} wiki chars).",
                jiraKey,
                asComment ? "comment" : "description",
                wikiMarkup.Length);

            return new PublishResult
            {
                JiraKey = jiraKey,
                SourceFilePath = filePath,
                IsDryRun = true,
                Succeeded = true,
                ConvertedWikiMarkup = wikiMarkup
            };
        }

        if (asComment)
        {
            await _jiraClient.AddCommentAsync(jiraKey, wikiMarkup, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _jiraClient.UpdateIssueDescriptionAsync(jiraKey, wikiMarkup, cancellationToken).ConfigureAwait(false);
        }

        var archivedPath = ArchivePublishedFile(filePath, bundleDirectory, jiraKey);
        _logger.LogInformation(
            "Published {JiraKey} ({Mode}) and archived to published/.",
            jiraKey,
            asComment ? "comment" : "description");

        return new PublishResult
        {
            JiraKey = jiraKey,
            SourceFilePath = filePath,
            IsDryRun = false,
            Succeeded = true,
            ConvertedWikiMarkup = wikiMarkup,
            ArchivedPath = archivedPath
        };
    }

    private static string ArchivePublishedFile(string sourceFilePath, string bundleDirectory, string jiraKey)
    {
        var publishedRoot = PathSanitizer.CombineSafe(bundleDirectory, PublishedFolderName);
        var safeKey = PathSanitizer.SanitizeSegment(jiraKey, "issue");
        var safeFileName = PathSanitizer.SanitizeFileName(Path.GetFileName(sourceFilePath), $"{safeKey}.md");
        var targetPath = PathSanitizer.CombineSafe(publishedRoot, safeKey, safeFileName);

        var targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        File.Copy(sourceFilePath, targetPath, overwrite: true);
        return targetPath;
    }

    private static List<string> ResolveMarkdownFiles(string inputPath)
    {
        var fullInput = Path.GetFullPath(inputPath);
        if (File.Exists(fullInput))
        {
            return [fullInput];
        }

        if (!Directory.Exists(fullInput))
        {
            throw new FileNotFoundException("Publish input path does not exist.", inputPath);
        }

        var taskFiles = Directory.EnumerateFiles(fullInput, "*_task.md", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (taskFiles.Count > 0)
        {
            return taskFiles;
        }

        return Directory.EnumerateFiles(fullInput, "*.md", SearchOption.AllDirectories)
            .Where(p =>
            {
                var name = Path.GetFileName(p);
                return !string.Equals(name, "_index.md", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "_redaction_report.md", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (string Frontmatter, string Body, int BodyLineOffset) SplitFrontmatter(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (string.Empty, content, 0);
        }

        var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (endIdx < 0)
        {
            if (normalized.EndsWith("\n---", StringComparison.Ordinal))
            {
                return (normalized[4..^4], string.Empty, normalized.Count(c => c == '\n'));
            }

            return (string.Empty, content, 0);
        }

        var frontmatter = normalized[4..endIdx];
        var bodyStart = endIdx + 5;
        var body = normalized[bodyStart..];
        var bodyLineOffset = normalized[..bodyStart].Count(c => c == '\n');
        return (frontmatter, body, bodyLineOffset);
    }

    private static string? ExtractJiraKey(string frontmatter, string filePath)
    {
        if (!string.IsNullOrEmpty(frontmatter))
        {
            var match = FrontmatterKeyRegex().Match(frontmatter);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim().Trim('"', '\'');
            }
        }

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        var fileMatch = JiraKeyPrefixRegex().Match(fileName);
        if (fileMatch.Success)
        {
            return fileMatch.Groups[1].Value;
        }

        return null;
    }

    [GeneratedRegex(@"^key:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterKeyRegex();

    [GeneratedRegex(@"^([A-Z][A-Z0-9_]+-\d+)(?:_|$)", RegexOptions.CultureInvariant)]
    private static partial Regex JiraKeyPrefixRegex();
}
