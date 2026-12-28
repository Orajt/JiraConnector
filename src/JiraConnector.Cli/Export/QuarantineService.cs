using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;
using Microsoft.Extensions.Logging;

namespace JiraConnector.Cli.Export;

/// <summary>
/// Manages redacted images inside _quarantine_images/ and the human-in-the-loop
/// approve workflow moving verified images into ready_for_claude/.../images/.
/// Raw unredacted images are never handled or persisted by this service.
/// </summary>
public sealed class QuarantineService : IQuarantineService
{
    public const string QuarantineFolderName = "_quarantine_images";
    public const string ReadyFolderName = "ready_for_claude";
    public const string ImagesSubfolderName = "images";

    private readonly ILogger<QuarantineService> _logger;

    public QuarantineService(ILogger<QuarantineService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Persists already-redacted image bytes to _quarantine_images/<Category>/<Folder>/<file>_REDACTED.<ext>.
    /// </summary>
    public async Task<QuarantineEntry> SaveRedactedImageAsync(
        string bundleDirectory,
        RedactedImageResult image,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(image);

        var category = NormalizeCategory(image.SourceCategory);
        var folder = PathSanitizer.SanitizeSegment(image.SourceFolder, "unknown");
        var fileName = EnsureRedactedSuffix(PathSanitizer.SanitizeFileName(image.RedactedFileName, "image_REDACTED.png"));

        var quarantineRoot = PathSanitizer.CombineSafe(bundleDirectory, QuarantineFolderName);
        var quarantinePath = PathSanitizer.CombineSafe(quarantineRoot, category, folder, fileName);
        var targetApprovedPath = PathSanitizer.CombineSafe(
            bundleDirectory,
            ReadyFolderName,
            category,
            folder,
            ImagesSubfolderName,
            fileName);

        var parentDir = Path.GetDirectoryName(quarantinePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await File.WriteAllBytesAsync(quarantinePath, image.RedactedBytes, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Saved redacted image to quarantine: {Category}/{Folder}/{FileName}.",
            category,
            folder,
            fileName);

        return new QuarantineEntry(category, folder, fileName, quarantinePath, targetApprovedPath);
    }

    public IReadOnlyList<QuarantineEntry> ListPendingImages(string bundleDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);

        var quarantineRoot = PathSanitizer.CombineSafe(bundleDirectory, QuarantineFolderName);
        if (!Directory.Exists(quarantineRoot))
        {
            return [];
        }

        var entries = new List<QuarantineEntry>();
        foreach (var category in new[] { "Jira", "Confluence" })
        {
            var categoryDir = PathSanitizer.CombineSafe(quarantineRoot, category);
            if (!Directory.Exists(categoryDir))
            {
                continue;
            }

            foreach (var folderDir in Directory.EnumerateDirectories(categoryDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var folderName = Path.GetFileName(folderDir);
                foreach (var filePath in Directory.EnumerateFiles(folderDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    var fileName = Path.GetFileName(filePath);
                    var targetApprovedPath = PathSanitizer.CombineSafe(
                        bundleDirectory,
                        ReadyFolderName,
                        category,
                        folderName,
                        ImagesSubfolderName,
                        fileName);

                    entries.Add(new QuarantineEntry(
                        category,
                        folderName,
                        fileName,
                        filePath,
                        targetApprovedPath));
                }
            }
        }

        return entries;
    }

    public async Task<IReadOnlyList<QuarantineEntry>> ApproveImagesAsync(
        string bundleDirectory,
        bool approveAll,
        string? specificRelativeFile = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);

        if (!approveAll && string.IsNullOrWhiteSpace(specificRelativeFile))
        {
            throw new ArgumentException("Specify either approveAll=true or a relative file/folder selector.", nameof(specificRelativeFile));
        }

        var pending = ListPendingImages(bundleDirectory);
        if (pending.Count == 0)
        {
            return [];
        }

        var quarantineRoot = PathSanitizer.CombineSafe(bundleDirectory, QuarantineFolderName);
        var toApprove = approveAll
            ? pending
            : FilterEntries(quarantineRoot, pending, specificRelativeFile!);

        var approved = new List<QuarantineEntry>(toApprove.Count);
        foreach (var entry in toApprove)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Re-validate both source and destination stay within their expected roots.
            PathSanitizer.EnsurePathWithinRoot(quarantineRoot, entry.QuarantineFullPath);
            var readyRoot = PathSanitizer.CombineSafe(bundleDirectory, ReadyFolderName);
            PathSanitizer.EnsurePathWithinRoot(readyRoot, entry.TargetApprovedFullPath);

            var targetDir = Path.GetDirectoryName(entry.TargetApprovedFullPath);
            if (!string.IsNullOrEmpty(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            File.Move(entry.QuarantineFullPath, entry.TargetApprovedFullPath, overwrite: true);
            await UpdateMarkdownImageReferencesAsync(bundleDirectory, entry, cancellationToken).ConfigureAwait(false);

            approved.Add(entry);
            _logger.LogInformation(
                "Approved redacted image: {Category}/{Folder}/{FileName}.",
                entry.SourceCategory,
                entry.SourceFolder,
                entry.FileName);
        }

        return approved;
    }

    private static List<QuarantineEntry> FilterEntries(
        string quarantineRoot,
        IReadOnlyList<QuarantineEntry> pending,
        string selector)
    {
        var normalized = selector.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Selector contains disallowed path traversal segment.");
        }

        // Reject absolute paths escaping quarantine root.
        if (Path.IsPathRooted(selector))
        {
            var fullSelector = PathSanitizer.EnsurePathWithinRoot(quarantineRoot, selector);
            return pending
                .Where(e => string.Equals(e.QuarantineFullPath, fullSelector, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var normalizedWithoutPrefix = normalized.StartsWith($"{QuarantineFolderName}/", StringComparison.OrdinalIgnoreCase)
            ? normalized[(QuarantineFolderName.Length + 1)..]
            : normalized;

        return pending.Where(entry =>
        {
            var relFromQuarantine = $"{entry.SourceCategory}/{entry.SourceFolder}/{entry.FileName}";
            var relFolder = $"{entry.SourceCategory}/{entry.SourceFolder}";
            return string.Equals(relFromQuarantine, normalizedWithoutPrefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(relFolder, normalizedWithoutPrefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.SourceFolder, normalizedWithoutPrefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.FileName, normalizedWithoutPrefix, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    private static async Task UpdateMarkdownImageReferencesAsync(
        string bundleDirectory,
        QuarantineEntry entry,
        CancellationToken cancellationToken)
    {
        var itemDir = PathSanitizer.CombineSafe(
            bundleDirectory,
            ReadyFolderName,
            entry.SourceCategory,
            entry.SourceFolder);

        if (!Directory.Exists(itemDir))
        {
            return;
        }

        var oldRef = $"../../../{QuarantineFolderName}/{entry.SourceCategory}/{entry.SourceFolder}/{entry.FileName}";
        var newRef = $"{ImagesSubfolderName}/{entry.FileName}";
        var originalFileName = GetOriginalFileNameFromRedacted(entry.FileName);
        var oldInlineRef = originalFileName is not null
            ? $"{ImagesSubfolderName}/{originalFileName}"
            : null;

        foreach (var mdFile in Directory.EnumerateFiles(itemDir, "*.md"))
        {
            var content = await File.ReadAllTextAsync(mdFile, cancellationToken).ConfigureAwait(false);
            var updated = content.Replace(oldRef, newRef, StringComparison.Ordinal);
            if (oldInlineRef is not null)
            {
                updated = updated.Replace(oldInlineRef, newRef, StringComparison.Ordinal);
            }

            if (string.Equals(updated, content, StringComparison.Ordinal))
            {
                continue;
            }

            await File.WriteAllTextAsync(mdFile, updated, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? GetOriginalFileNameFromRedacted(string redactedFileName)
    {
        const string suffix = "_REDACTED";
        var baseName = Path.GetFileNameWithoutExtension(redactedFileName);
        var ext = Path.GetExtension(redactedFileName);
        if (!baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var originalBase = baseName[..^suffix.Length];
        return string.IsNullOrEmpty(originalBase) ? null : $"{originalBase}{ext}";
    }

    private static string NormalizeCategory(string? sourceCategory)
    {
        if (string.Equals(sourceCategory, "Confluence", StringComparison.OrdinalIgnoreCase))
        {
            return "Confluence";
        }

        return "Jira";
    }

    private static string EnsureRedactedSuffix(string fileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        if (baseName.EndsWith("_REDACTED", StringComparison.OrdinalIgnoreCase))
        {
            return fileName;
        }

        return $"{baseName}_REDACTED{ext}";
    }
}
