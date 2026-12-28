using System.Collections.Concurrent;

namespace JiraConnector.Cli.PiiEngine;

/// <summary>
/// Layer 1 metadata pseudonymizer.
/// Deterministically maps author/reporter/commenter identifiers to [Użytkownik_1], [Użytkownik_2], ...
/// consistently across a single bundle. Mapping lives strictly in RAM and is never persisted or logged.
/// </summary>
public sealed class MetadataPseudonymizer
{
    private readonly ConcurrentDictionary<string, string> _userMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _allocationLock = new();
    private int _nextIndex;

    public int PseudonymizedCount => Volatile.Read(ref _nextIndex);

    /// <summary>
    /// Returns a consistent pseudonym placeholder for the given raw identity, or empty string if blank.
    /// </summary>
    public string Pseudonymize(string? rawIdentity)
    {
        if (string.IsNullOrWhiteSpace(rawIdentity))
        {
            return string.Empty;
        }

        var normalized = rawIdentity.Trim();
        if (_userMap.TryGetValue(normalized, out var existing))
        {
            return existing;
        }

        lock (_allocationLock)
        {
            if (_userMap.TryGetValue(normalized, out existing))
            {
                return existing;
            }

            var index = ++_nextIndex;
            var placeholder = $"[Użytkownik_{index}]";
            _userMap[normalized] = placeholder;
            return placeholder;
        }
    }

    public void Reset()
    {
        lock (_allocationLock)
        {
            _userMap.Clear();
            _nextIndex = 0;
        }
    }
}
