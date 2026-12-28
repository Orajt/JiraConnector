using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ReverseMarkdown;

namespace JiraConnector.Cli.Atlassian;

/// <summary>
/// Represents a Confluence page reference discovered inside XHTML storage format or URLs.
/// </summary>
public sealed record ConfluenceLinkReference(
    string? PageId,
    string? SpaceKey,
    string? Title,
    string? RawUrl)
{
    public bool HasPageId => !string.IsNullOrWhiteSpace(PageId);
    public bool HasSpaceAndTitle => !string.IsNullOrWhiteSpace(SpaceKey) && !string.IsNullOrWhiteSpace(Title);
}

/// <summary>
/// Result of converting Confluence XHTML storage format to clean Markdown.
/// </summary>
public sealed record ConfluenceConversionResult(
    string Markdown,
    int OutOfScopeLinkCount);

/// <summary>
/// Parses Confluence XHTML storage format using AngleSharp, strips navigation macros,
/// extracts outgoing page links, rewrites out-of-scope (&gt;L2) links, and converts to Markdown
/// using ReverseMarkdown.
/// </summary>
public sealed partial class ConfluenceHtmlConverter
{
    private static readonly HashSet<string> NavigationMacros = new(StringComparer.OrdinalIgnoreCase)
    {
        "toc",
        "toc-zone",
        "children",
        "pagetree",
        "recently-updated",
        "childtabs",
        "livesearch",
        "breadcrumb",
        "navmap"
    };

    private static readonly HashSet<string> CalloutMacros = new(StringComparer.OrdinalIgnoreCase)
    {
        "info",
        "note",
        "warning",
        "tip",
        "panel"
    };

    private readonly HtmlParser _htmlParser = new();
    private readonly Converter _markdownConverter = new(new Config
    {
        UnknownTags = Config.UnknownTagsOption.Bypass,
        GithubFlavored = true,
        RemoveComments = true,
        SmartHrefHandling = true,
        SuppressDivNewlines = false
    });

    /// <summary>
    /// Extracts all Confluence page references from XHTML storage markup (both ac:link and a[href]).
    /// </summary>
    public IReadOnlyList<ConfluenceLinkReference> ExtractOutgoingLinks(
        string? xhtml,
        string? confluenceBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(xhtml))
        {
            return [];
        }

        var preprocessed = PreprocessConfluenceXhtml(xhtml);
        var document = _htmlParser.ParseDocument($"<body>{preprocessed}</body>");
        var results = new List<ConfluenceLinkReference>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. <ac:link> containing <ri:page .../>
        foreach (var acLink in document.QuerySelectorAll("*").Where(e => IsTag(e, "ac:link")).ToList())
        {
            var riPage = acLink.QuerySelectorAll("*").FirstOrDefault(e => IsTag(e, "ri:page"));
            if (riPage is null)
            {
                continue;
            }

            var spaceKey = riPage.GetAttribute("ri:space-key");
            var title = riPage.GetAttribute("ri:content-title");
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var dedupKey = $"st:{spaceKey ?? ""}:{title}";
            if (seenKeys.Add(dedupKey))
            {
                results.Add(new ConfluenceLinkReference(null, spaceKey, title, null));
            }
        }

        // 2. <a href="..."> pointing to Confluence pages
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var parsed = TryParseConfluenceUrl(href, confluenceBaseUrl);
            if (parsed is null)
            {
                continue;
            }

            var linkText = anchor.TextContent?.Trim();
            var finalRef = parsed with
            {
                Title = !string.IsNullOrWhiteSpace(parsed.Title) ? parsed.Title : linkText
            };

            var dedupKey = finalRef.HasPageId
                ? $"id:{finalRef.PageId}"
                : $"st:{finalRef.SpaceKey ?? ""}:{finalRef.Title ?? ""}";

            if (seenKeys.Add(dedupKey))
            {
                results.Add(finalRef);
            }
        }

        return results;
    }

    /// <summary>
    /// Converts Confluence storage XHTML to clean Markdown.
    /// If <paramref name="outOfScopeTitleResolver"/> returns a non-null title for a link reference,
    /// that link is replaced with <c>[Link poza zakresem eksportu (poziom &gt;2): &lt;Tytuł&gt;]</c>.
    /// </summary>
    public ConfluenceConversionResult ConvertToMarkdown(
        string? xhtml,
        string? confluenceBaseUrl = null,
        Func<ConfluenceLinkReference, string?>? outOfScopeTitleResolver = null)
    {
        if (string.IsNullOrWhiteSpace(xhtml))
        {
            return new ConfluenceConversionResult(string.Empty, 0);
        }

        var preprocessed = PreprocessConfluenceXhtml(xhtml);
        var document = _htmlParser.ParseDocument($"<body>{preprocessed}</body>");
        var body = document.Body;
        if (body is null)
        {
            return new ConfluenceConversionResult(string.Empty, 0);
        }

        var outOfScopeCount = 0;
        var outOfScopePlaceholders = new List<(string Token, string Text)>();

        // 1. Handle <ac:structured-macro> elements
        foreach (var macro in body.QuerySelectorAll("*").Where(e => IsTag(e, "ac:structured-macro")).ToList())
        {
            // Skip if already detached (nested inside a removed macro)
            if (macro.Parent is null)
            {
                continue;
            }

            var macroName = macro.GetAttribute("ac:name") ?? string.Empty;

            if (NavigationMacros.Contains(macroName))
            {
                macro.Remove();
                continue;
            }

            if (string.Equals(macroName, "code", StringComparison.OrdinalIgnoreCase))
            {
                var language = macro.QuerySelectorAll("*")
                    .FirstOrDefault(e => IsTag(e, "ac:parameter")
                        && string.Equals(e.GetAttribute("ac:name"), "language", StringComparison.OrdinalIgnoreCase))
                    ?.TextContent.Trim() ?? string.Empty;

                var codeText = macro.QuerySelectorAll("*")
                    .FirstOrDefault(e => IsTag(e, "ac:plain-text-body"))
                    ?.TextContent ?? string.Empty;

                var pre = document.CreateElement("pre");
                var code = document.CreateElement("code");
                if (!string.IsNullOrEmpty(language))
                {
                    code.SetAttribute("class", $"language-{language}");
                }

                code.TextContent = codeText.TrimEnd('\r', '\n');
                pre.AppendChild(code);
                macro.Replace(pre);
                continue;
            }

            if (CalloutMacros.Contains(macroName))
            {
                var richBody = macro.QuerySelectorAll("*")
                    .FirstOrDefault(e => IsTag(e, "ac:rich-text-body"));

                if (richBody is not null)
                {
                    var blockquote = document.CreateElement("blockquote");
                    blockquote.InnerHtml = richBody.InnerHtml;
                    macro.Replace(blockquote);
                }
                else
                {
                    macro.Remove();
                }

                continue;
            }

            // For other macros containing rich-text-body (e.g. expand), unwrap the body
            var fallbackRichBody = macro.QuerySelectorAll("*")
                .FirstOrDefault(e => IsTag(e, "ac:rich-text-body"));
            if (fallbackRichBody is not null)
            {
                var wrapper = document.CreateElement("div");
                wrapper.InnerHtml = fallbackRichBody.InnerHtml;
                macro.Replace(wrapper);
            }
            else
            {
                macro.Remove();
            }
        }

        // 2. Handle <ac:image> elements
        foreach (var acImage in body.QuerySelectorAll("*").Where(e => IsTag(e, "ac:image")).ToList())
        {
            if (acImage.Parent is null)
            {
                continue;
            }

            var attachment = acImage.QuerySelectorAll("*").FirstOrDefault(e => IsTag(e, "ri:attachment"));
            var fileName = attachment?.GetAttribute("ri:filename");
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                var img = document.CreateElement("img");
                img.SetAttribute("src", $"images/{fileName}");
                img.SetAttribute("alt", acImage.GetAttribute("ac:alt") ?? fileName);
                acImage.Replace(img);
            }
            else
            {
                var urlEl = acImage.QuerySelectorAll("*").FirstOrDefault(e => IsTag(e, "ri:url"));
                var urlVal = urlEl?.GetAttribute("ri:value");
                if (!string.IsNullOrWhiteSpace(urlVal))
                {
                    var img = document.CreateElement("img");
                    img.SetAttribute("src", urlVal);
                    img.SetAttribute("alt", acImage.GetAttribute("ac:alt") ?? "image");
                    acImage.Replace(img);
                }
                else
                {
                    acImage.Remove();
                }
            }
        }

        // 3. Handle <ac:link> elements
        foreach (var acLink in body.QuerySelectorAll("*").Where(e => IsTag(e, "ac:link")).ToList())
        {
            if (acLink.Parent is null)
            {
                continue;
            }

            var riPage = acLink.QuerySelectorAll("*").FirstOrDefault(e => IsTag(e, "ri:page"));
            if (riPage is null)
            {
                // Unwrap non-page links (e.g. user mentions or attachment links)
                var textBody = acLink.QuerySelectorAll("*")
                    .FirstOrDefault(e => IsTag(e, "ac:plain-text-link-body") || IsTag(e, "ac:link-body"));
                acLink.Replace(document.CreateTextNode(textBody?.TextContent.Trim() ?? acLink.TextContent.Trim()));
                continue;
            }

            var spaceKey = riPage.GetAttribute("ri:space-key");
            var contentTitle = riPage.GetAttribute("ri:content-title") ?? string.Empty;
            var linkBody = acLink.QuerySelectorAll("*")
                .FirstOrDefault(e => IsTag(e, "ac:plain-text-link-body") || IsTag(e, "ac:link-body"));
            var displayTitle = !string.IsNullOrWhiteSpace(linkBody?.TextContent)
                ? linkBody.TextContent.Trim()
                : contentTitle;

            var linkRef = new ConfluenceLinkReference(null, spaceKey, contentTitle, null);
            var outOfScopeTitle = outOfScopeTitleResolver?.Invoke(linkRef);
            if (!string.IsNullOrWhiteSpace(outOfScopeTitle))
            {
                outOfScopeCount++;
                var token = $"CONFLOUTOFSCOPE{outOfScopePlaceholders.Count}TOKEN";
                var literal = $"[Link poza zakresem eksportu (poziom >2): {outOfScopeTitle}]";
                outOfScopePlaceholders.Add((token, literal));
                acLink.Replace(document.CreateTextNode(token));
            }
            else
            {
                acLink.Replace(document.CreateTextNode(displayTitle));
            }
        }

        // 4. Handle <a href="..."> pointing to Confluence pages
        foreach (var anchor in body.QuerySelectorAll("a[href]").ToList())
        {
            if (anchor.Parent is null)
            {
                continue;
            }

            var href = anchor.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var parsed = TryParseConfluenceUrl(href, confluenceBaseUrl);
            if (parsed is null)
            {
                continue;
            }

            var displayTitle = !string.IsNullOrWhiteSpace(anchor.TextContent)
                ? anchor.TextContent.Trim()
                : !string.IsNullOrWhiteSpace(parsed.Title)
                    ? parsed.Title!
                    : parsed.PageId ?? href;

            var linkRef = parsed with { Title = displayTitle };
            var outOfScopeTitle = outOfScopeTitleResolver?.Invoke(linkRef);
            if (!string.IsNullOrWhiteSpace(outOfScopeTitle))
            {
                outOfScopeCount++;
                var token = $"CONFLOUTOFSCOPE{outOfScopePlaceholders.Count}TOKEN";
                var literal = $"[Link poza zakresem eksportu (poziom >2): {outOfScopeTitle}]";
                outOfScopePlaceholders.Add((token, literal));
                anchor.Replace(document.CreateTextNode(token));
            }
        }

        // 5. Remove leftover Confluence-only helper tags that contain no useful text
        foreach (var el in body.QuerySelectorAll("*").Where(e => IsTag(e, "ac:parameter") || e.LocalName.StartsWith("ri:", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (el.Parent is not null)
            {
                el.Remove();
            }
        }

        var markdown = _markdownConverter.Convert(body.InnerHtml);
        foreach (var (token, literal) in outOfScopePlaceholders)
        {
            markdown = markdown.Replace(token, literal, StringComparison.Ordinal);
        }

        markdown = NormalizeMarkdownWhitespace(markdown);

        return new ConfluenceConversionResult(markdown, outOfScopeCount);
    }

    /// <summary>
    /// Attempts to parse a URL as a Confluence page link (supports Cloud and Data Center formats).
    /// </summary>
    public static ConfluenceLinkReference? TryParseConfluenceUrl(string url, string? confluenceBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();

        // If a base URL is provided and the URL is absolute, ensure host matches
        if (!string.IsNullOrWhiteSpace(confluenceBaseUrl)
            && Uri.TryCreate(confluenceBaseUrl, UriKind.Absolute, out var baseUri)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var candidateUri))
        {
            if (!string.Equals(baseUri.Host, candidateUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        // Pattern 1: /spaces/{SPACE}/pages/{ID}[/{Title}] (Cloud / modern DC)
        var spacesMatch = SpacesPagesRegex().Match(trimmed);
        if (spacesMatch.Success)
        {
            var spaceKey = Uri.UnescapeDataString(spacesMatch.Groups["space"].Value);
            var pageId = spacesMatch.Groups["id"].Value;
            var title = spacesMatch.Groups["title"].Success
                ? Uri.UnescapeDataString(spacesMatch.Groups["title"].Value.Replace('+', ' '))
                : null;
            return new ConfluenceLinkReference(pageId, spaceKey, title, trimmed);
        }

        // Pattern 2: /pages/viewpage.action?pageId={ID} (Data Center / Server)
        var viewPageMatch = ViewPageActionRegex().Match(trimmed);
        if (viewPageMatch.Success)
        {
            return new ConfluenceLinkReference(viewPageMatch.Groups["id"].Value, null, null, trimmed);
        }

        // Pattern 3: /display/{SPACE}/{Title} (Data Center / Server)
        var displayMatch = DisplayUrlRegex().Match(trimmed);
        if (displayMatch.Success)
        {
            var spaceKey = Uri.UnescapeDataString(displayMatch.Groups["space"].Value);
            var title = Uri.UnescapeDataString(displayMatch.Groups["title"].Value.Replace('+', ' '));
            return new ConfluenceLinkReference(null, spaceKey, title, trimmed);
        }

        return null;
    }

    /// <summary>
    /// Extracts Confluence URLs from plain text (e.g., Jira issue descriptions and comments).
    /// </summary>
    public static IReadOnlyList<ConfluenceLinkReference> ExtractConfluenceUrlsFromText(
        string? text,
        string? confluenceBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var results = new List<ConfluenceLinkReference>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in UrlInTextRegex().Matches(text))
        {
            var url = match.Value.TrimEnd('.', ',', ';', ')', ']', '>', '"', '\'');
            var parsed = TryParseConfluenceUrl(url, confluenceBaseUrl);
            if (parsed is null)
            {
                continue;
            }

            var key = parsed.HasPageId
                ? $"id:{parsed.PageId}"
                : $"st:{parsed.SpaceKey ?? ""}:{parsed.Title ?? ""}";

            if (seen.Add(key))
            {
                results.Add(parsed);
            }
        }

        return results;
    }

    private static string PreprocessConfluenceXhtml(string xhtml)
    {
        var withEncodedCData = CDataRegex().Replace(xhtml, match =>
            WebUtility.HtmlEncode(match.Groups["content"].Value));

        // HTML5 parsers do not treat self-closing custom tags (<ac:structured-macro ... />) as void elements.
        // Expand them explicitly so subsequent content is never swallowed inside the element.
        return SelfClosingConfluenceTagRegex().Replace(
            withEncodedCData,
            "<${tag}${attrs}></${tag}>");
    }

    private static bool IsTag(IElement element, string tagName)
    {
        return string.Equals(element.LocalName, tagName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(element.TagName, tagName, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMarkdownWhitespace(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = MultipleBlankLinesRegex().Replace(normalized, "\n\n");
        return normalized.Trim();
    }

    [GeneratedRegex(@"<!\[CDATA\[(?<content>[\s\S]*?)\]\]>")]
    private static partial Regex CDataRegex();

    [GeneratedRegex(@"<(?<tag>(?:ac|ri):[a-zA-Z0-9_-]+)(?<attrs>[^>]*?)\s*/>")]
    private static partial Regex SelfClosingConfluenceTagRegex();

    [GeneratedRegex(@"https?://[^\s<>""'\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlInTextRegex();

    [GeneratedRegex(@"/spaces/(?<space>[^/?#]+)/pages/(?<id>\d+)(?:/(?<title>[^?#]*))?", RegexOptions.IgnoreCase)]
    private static partial Regex SpacesPagesRegex();

    [GeneratedRegex(@"/pages/viewpage\.action\?(?:[^#]*&)?pageId=(?<id>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ViewPageActionRegex();

    [GeneratedRegex(@"/display/(?<space>[^/?#]+)/(?<title>[^?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayUrlRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultipleBlankLinesRegex();
}
