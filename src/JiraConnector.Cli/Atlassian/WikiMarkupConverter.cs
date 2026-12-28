using System.Text;
using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Contracts;

namespace JiraConnector.Cli.Atlassian;

/// <summary>
/// Converts refined Markdown into Jira Wiki Markup (REST API v2).
/// </summary>
public sealed partial class WikiMarkupConverter : IWikiMarkupConverter
{
    private const string InlineTokenPrefix = "\uE000CODE_";
    private const string InlineTokenSuffix = "\uE001";

    public string ConvertMarkdownToJiraWiki(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return string.Empty;
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var output = new List<string>(lines.Length);

        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];

            // Fenced code blocks: ```lang ... ```
            var fenceMatch = CodeFenceRegex().Match(line);
            if (fenceMatch.Success)
            {
                var lang = fenceMatch.Groups["lang"].Value.Trim();
                output.Add(string.IsNullOrEmpty(lang) ? "{code}" : $"{{code:{lang}}}");
                i++;

                while (i < lines.Length && !CodeFenceCloseRegex().IsMatch(lines[i]))
                {
                    output.Add(lines[i]);
                    i++;
                }

                output.Add("{code}");
                if (i < lines.Length)
                {
                    i++; // Skip closing fence
                }

                continue;
            }

            // Blockquotes: group consecutive '>' lines
            if (BlockquoteRegex().IsMatch(line))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length)
                {
                    var bqMatch = BlockquoteRegex().Match(lines[i]);
                    if (!bqMatch.Success)
                    {
                        break;
                    }

                    quoteLines.Add(ConvertInline(bqMatch.Groups["content"].Value));
                    i++;
                }

                output.Add("{quote}");
                output.AddRange(quoteLines);
                output.Add("{quote}");
                continue;
            }

            // Markdown tables: header row followed by separator row
            if (LooksLikeTableRow(line) && i + 1 < lines.Length && IsTableSeparatorRow(lines[i + 1]))
            {
                var headerCells = SplitTableCells(line).Select(ConvertInline);
                output.Add($"||{string.Join("||", headerCells)}||");
                i += 2; // Skip header and separator

                while (i < lines.Length && LooksLikeTableRow(lines[i]))
                {
                    var bodyCells = SplitTableCells(lines[i]).Select(ConvertInline);
                    output.Add($"|{string.Join("|", bodyCells)}|");
                    i++;
                }

                continue;
            }

            // Horizontal rule
            if (HorizontalRuleRegex().IsMatch(line))
            {
                output.Add("----");
                i++;
                continue;
            }

            // Headings: # .. ######
            var headingMatch = HeadingRegex().Match(line);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups["hashes"].Value.Length;
                var content = ConvertInline(headingMatch.Groups["content"].Value.Trim());
                output.Add($"h{level}. {content}");
                i++;
                continue;
            }

            // Bullet lists
            var bulletMatch = BulletListRegex().Match(line);
            if (bulletMatch.Success)
            {
                var level = CalculateListLevel(bulletMatch.Groups["indent"].Value);
                var marker = new string('*', level);
                var content = ConvertInline(bulletMatch.Groups["content"].Value);
                output.Add($"{marker} {content}");
                i++;
                continue;
            }

            // Numbered lists
            var numberedMatch = NumberedListRegex().Match(line);
            if (numberedMatch.Success)
            {
                var level = CalculateListLevel(numberedMatch.Groups["indent"].Value);
                var marker = new string('#', level);
                var content = ConvertInline(numberedMatch.Groups["content"].Value);
                output.Add($"{marker} {content}");
                i++;
                continue;
            }

            output.Add(ConvertInline(line));
            i++;
        }

        return string.Join('\n', output);
    }

    private static string ConvertInline(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // 1. Protect inline code spans (`code` -> {{code}}) so inner characters are not transformed
        var protectedCodes = new List<string>();
        var result = InlineCodeRegex().Replace(text, match =>
        {
            var token = $"{InlineTokenPrefix}{protectedCodes.Count}{InlineTokenSuffix}";
            protectedCodes.Add($"{{{{{match.Groups["code"].Value}}}}}");
            return token;
        });

        // 2. Images: ![alt](url) -> !url!
        result = ImageRegex().Replace(result, match =>
        {
            var url = match.Groups["url"].Value.Trim();
            return $"!{url}!";
        });

        // 3. Links: [text](url) -> [text|url]
        result = LinkRegex().Replace(result, match =>
        {
            var label = match.Groups["text"].Value;
            var url = match.Groups["url"].Value.Trim();
            return $"[{label}|{url}]";
        });

        // 4. Protect bold+italic (***text***) and bold (**text** / __text__) with placeholders
        // so the subsequent italic pass does not corrupt Jira's single *bold* markers.
        var protectedFormats = new List<string>();
        string StoreFormat(string formatted)
        {
            var token = $"{InlineTokenPrefix}F{protectedFormats.Count}{InlineTokenSuffix}";
            protectedFormats.Add(formatted);
            return token;
        }

        result = BoldItalicRegex().Replace(result, m => StoreFormat($"*_{m.Groups["content"].Value}_*"));
        result = BoldAsteriskRegex().Replace(result, m => StoreFormat($"*{m.Groups["content"].Value}*"));
        result = BoldUnderscoreRegex().Replace(result, m => StoreFormat($"*{m.Groups["content"].Value}*"));

        // 5. Strikethrough: ~~text~~ -> -text-
        result = StrikethroughRegex().Replace(result, m => StoreFormat($"-{m.Groups["content"].Value}-"));

        // 6. Italic: *text* -> _text_ (underscore italic is already Jira syntax)
        result = ItalicAsteriskRegex().Replace(result, m => $"_{m.Groups["content"].Value}_");

        // 7. Restore protected formats and inline code spans
        for (var idx = protectedFormats.Count - 1; idx >= 0; idx--)
        {
            result = result.Replace($"{InlineTokenPrefix}F{idx}{InlineTokenSuffix}", protectedFormats[idx]);
        }

        for (var idx = protectedCodes.Count - 1; idx >= 0; idx--)
        {
            result = result.Replace($"{InlineTokenPrefix}{idx}{InlineTokenSuffix}", protectedCodes[idx]);
        }

        return result;
    }

    private static int CalculateListLevel(string indent)
    {
        if (string.IsNullOrEmpty(indent))
        {
            return 1;
        }

        var spaces = 0;
        foreach (var ch in indent)
        {
            spaces += ch == '\t' ? 2 : 1;
        }

        return Math.Clamp((spaces / 2) + 1, 1, 5);
    }

    private static bool LooksLikeTableRow(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= 2 && trimmed.StartsWith('|') && trimmed.EndsWith('|');
    }

    private static bool IsTableSeparatorRow(string line)
    {
        if (!LooksLikeTableRow(line))
        {
            return false;
        }

        var cells = SplitTableCells(line);
        return cells.Count > 0 && cells.All(cell => TableSeparatorCellRegex().IsMatch(cell));
    }

    private static List<string> SplitTableCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|'))
        {
            trimmed = trimmed[..^1];
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        var escaped = false;

        foreach (var ch in trimmed)
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
                continue;
            }

            if (ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (ch == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    [GeneratedRegex(@"^```(?<lang>[^\s`]*)\s*$")]
    private static partial Regex CodeFenceRegex();

    [GeneratedRegex(@"^```\s*$")]
    private static partial Regex CodeFenceCloseRegex();

    [GeneratedRegex(@"^>\s?(?<content>.*)$")]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex(@"^\s*(?:---+|\*\*\*+|___+)\s*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<content>.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)[-*+]\s+(?<content>.+)$")]
    private static partial Regex BulletListRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)\d+[.)]\s+(?<content>.+)$")]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"`(?<code>[^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<url>[^)]+)\)")]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\((?<url>[^)]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\*\*\*(?<content>[^*]+)\*\*\*")]
    private static partial Regex BoldItalicRegex();

    [GeneratedRegex(@"\*\*(?<content>(?:(?!\*\*).)+)\*\*")]
    private static partial Regex BoldAsteriskRegex();

    [GeneratedRegex(@"__(?<content>(?:(?!__).)+)__")]
    private static partial Regex BoldUnderscoreRegex();

    [GeneratedRegex(@"~~(?<content>(?:(?!~~).)+)~~")]
    private static partial Regex StrikethroughRegex();

    [GeneratedRegex(@"(?<!\*)\*(?<content>[^*\n]+?)\*(?!\*)")]
    private static partial Regex ItalicAsteriskRegex();

    [GeneratedRegex(@"^:?-{2,}:?$")]
    private static partial Regex TableSeparatorCellRegex();
}
