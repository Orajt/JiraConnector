using System.Text;

namespace JiraConnector.Cli.Export;

/// <summary>
/// Utility helpers preventing path traversal and normalizing folder/file segments safely.
/// </summary>
internal static class PathSanitizer
{
    private static readonly HashSet<char> InvalidChars =
    [
        .. Path.GetInvalidFileNameChars(),
        '/',
        '\\',
        ':',
        '*',
        '?',
        '"',
        '<',
        '>',
        '|'
    ];

    public static string SanitizeSegment(string? rawSegment, string fallback = "item")
    {
        if (string.IsNullOrWhiteSpace(rawSegment))
        {
            return fallback;
        }

        var trimmed = rawSegment.Trim();
        var sb = new StringBuilder(trimmed.Length);

        foreach (var ch in trimmed)
        {
            if (InvalidChars.Contains(ch) || char.IsControl(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString();
        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim(' ', '.', '_');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string SanitizeFileName(string? rawFileName, string fallback = "file")
    {
        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            return fallback;
        }

        // Normalize Windows and POSIX separators before extracting basename.
        var normalized = rawFileName.Replace('\\', '/');
        var fileNameOnly = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(fileNameOnly))
        {
            return fallback;
        }

        var baseName = SanitizeSegment(Path.GetFileNameWithoutExtension(fileNameOnly), fallback);
        var rawExt = Path.GetExtension(fileNameOnly);
        var ext = string.Empty;
        if (!string.IsNullOrEmpty(rawExt))
        {
            var extBody = SanitizeSegment(rawExt.TrimStart('.'), string.Empty);
            if (!string.IsNullOrEmpty(extBody))
            {
                ext = "." + extBody;
            }
        }

        return baseName + ext;
    }

    public static string EnsurePathWithinRoot(string rootDirectory, string candidatePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);

        var fullRoot = Path.GetFullPath(rootDirectory);
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        var fullCandidate = Path.GetFullPath(candidatePath);
        if (!fullCandidate.Equals(fullRoot, StringComparison.Ordinal) &&
            !fullCandidate.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved path escapes the allowed root directory.");
        }

        return fullCandidate;
    }

    public static string CombineSafe(string rootDirectory, params string[] segments)
    {
        var current = Path.GetFullPath(rootDirectory);
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
        }

        return EnsurePathWithinRoot(rootDirectory, current);
    }
}
