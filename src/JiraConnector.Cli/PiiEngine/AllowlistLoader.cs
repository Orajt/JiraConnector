using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Anonymization;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// Loads and compiles allowlist.yaml via YamlDotNet.
/// CRITICAL SECURITY RULE (RODO): Allowlist applies EXCLUSIVELY to Layer 3 (Presidio NLP).
/// It must NEVER be passed to or used by Layer 1 or Layer 2.
/// </summary>
public sealed class AllowlistLoader
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private readonly ILogger<AllowlistLoader> _logger;
    private readonly IDeserializer _deserializer;

    public AllowlistLoader(ILogger<AllowlistLoader> logger)
    {
        _logger = logger;
        _deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
    }

    public CompiledAllowlist LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _logger.LogWarning("Allowlist path is empty; proceeding with empty allowlist (fail-safe).");
            return CompiledAllowlist.Empty;
        }

        var resolvedPath = ResolvePath(path);
        if (resolvedPath is null)
        {
            _logger.LogWarning("Allowlist file not found at configured path '{AllowlistPath}'; proceeding with empty allowlist (fail-safe).", path);
            return CompiledAllowlist.Empty;
        }

        var yamlContent = File.ReadAllText(resolvedPath);
        var config = ParseYaml(yamlContent);
        var compiled = Compile(config);

        _logger.LogInformation(
            "Loaded allowlist for Layer 3 (exact: {ExactCount}, regex: {RegexCount}).",
            compiled.ExactCount,
            compiled.RegexCount);

        return compiled;
    }

    public AllowlistConfig ParseYaml(string yamlContent)
    {
        if (string.IsNullOrWhiteSpace(yamlContent))
        {
            return new AllowlistConfig();
        }

        return _deserializer.Deserialize<AllowlistConfig>(yamlContent) ?? new AllowlistConfig();
    }

    public static CompiledAllowlist Compile(AllowlistConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exactPhraseRegexes = new List<Regex>();
        if (config.Exact is not null)
        {
            foreach (var entry in config.Exact)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                var trimmed = entry.Trim();
                exact.Add(trimmed);

                // Multi-word exact entries (e.g. "Telefon kontaktowy") also act as context spans
                // so partial NER hits like "Telefon" inside the phrase are suppressed safely.
                if (trimmed.Contains(' '))
                {
                    exactPhraseRegexes.Add(new Regex(
                        $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(trimmed)}(?![\p{{L}}\p{{N}}])",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                        RegexTimeout));
                }
            }
        }

        var regexes = new List<Regex>();
        if (config.Regex is not null)
        {
            foreach (var pattern in config.Regex)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                regexes.Add(new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                    RegexTimeout));
            }
        }

        return new CompiledAllowlist(exact, regexes, exactPhraseRegexes);
    }

    private static string? ResolvePath(string path)
    {
        if (Path.IsPathRooted(path))
        {
            return File.Exists(path) ? path : null;
        }

        var relativeToCwd = Path.GetFullPath(path);
        if (File.Exists(relativeToCwd))
        {
            return relativeToCwd;
        }

        var relativeToBase = Path.Combine(AppContext.BaseDirectory, path);
        return File.Exists(relativeToBase) ? relativeToBase : null;
    }
}

/// <summary>
/// Immutable, compiled allowlist matcher for Layer 3 (Presidio NLP) only.
/// Supports exact case-insensitive matches, full-span regex matches (Polish inflection),
/// and surrounding-context span checks (e.g. "Olsztynie" inside "Urząd Skarbowy w Olsztynie").
/// </summary>
public sealed class CompiledAllowlist
{
    public static CompiledAllowlist Empty { get; } = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        [],
        []);

    private readonly HashSet<string> _exact;
    private readonly List<Regex> _regexes;
    private readonly List<Regex> _exactPhraseRegexes;

    internal CompiledAllowlist(
        HashSet<string> exact,
        List<Regex> regexes,
        List<Regex> exactPhraseRegexes)
    {
        _exact = exact;
        _regexes = regexes;
        _exactPhraseRegexes = exactPhraseRegexes;
    }

    public int ExactCount => _exact.Count;
    public int RegexCount => _regexes.Count;

    /// <summary>
    /// Returns true if the entire candidate entity span matches an exact entry (case-insensitive)
    /// or is fully matched by one of the configured regex patterns (supporting Polish inflection).
    /// Requiring a full-span match prevents a short allowlisted token from suppressing a larger PII span.
    /// </summary>
    public bool IsAllowed(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (_exact.Contains(trimmed))
        {
            return true;
        }

        foreach (var regex in _regexes)
        {
            var match = regex.Match(trimmed);
            if (match.Success && match.Index == 0 && match.Length == trimmed.Length)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds all context spans inside fullText covered by allowlist regexes or multi-word exact phrases.
    /// A Layer 3 entity [start..end] is suppressed if any returned span covers it completely
    /// (allowedStart &lt;= start &amp;&amp; allowedEnd &gt;= end).
    /// </summary>
    public List<(int Start, int End)> FindAllowedSpans(string fullText)
    {
        if (string.IsNullOrEmpty(fullText) || (_regexes.Count == 0 && _exactPhraseRegexes.Count == 0))
        {
            return [];
        }

        var spans = new List<(int Start, int End)>();
        foreach (var regex in _regexes)
        {
            foreach (Match match in regex.Matches(fullText))
            {
                if (match.Success && match.Length > 0)
                {
                    spans.Add((match.Index, match.Index + match.Length));
                }
            }
        }

        foreach (var phraseRegex in _exactPhraseRegexes)
        {
            foreach (Match match in phraseRegex.Matches(fullText))
            {
                if (match.Success && match.Length > 0)
                {
                    spans.Add((match.Index, match.Index + match.Length));
                }
            }
        }

        return spans;
    }

    /// <summary>
    /// Returns true if the span [start..end] in fullText matches IsAllowed directly
    /// OR is completely covered by a surrounding allowlisted context span.
    /// </summary>
    public bool IsSpanAllowed(string fullText, int start, int end, IReadOnlyList<(int Start, int End)>? precomputedAllowedSpans = null)
    {
        if (string.IsNullOrEmpty(fullText) || start < 0 || end <= start || end > fullText.Length)
        {
            return false;
        }

        var candidate = fullText[start..end];
        if (IsAllowed(candidate))
        {
            return true;
        }

        var spans = precomputedAllowedSpans ?? FindAllowedSpans(fullText);
        foreach (var (aStart, aEnd) in spans)
        {
            if (aStart <= start && aEnd >= end)
            {
                return true;
            }
        }

        return false;
    }
}
