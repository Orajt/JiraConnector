using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraConnector.Cli.Atlassian;

/// <summary>
/// Confluence REST API client supporting L1/L2 bounded traversal, global pageId deduplication,
/// cycle protection, AllowedSpaces whitelist, MaxL2PagesPerL1 limit, XHTML -> Markdown conversion,
/// and RAM-only image attachment downloads.
/// </summary>
public sealed partial class ConfluenceClient : IConfluenceClient
{
    private readonly HttpClient _httpClient;
    private readonly ConfluenceOptions _options;
    private readonly JiraOptions _jiraOptions;
    private readonly ExportOptions _exportOptions;
    private readonly ConfluenceHtmlConverter _htmlConverter;
    private readonly ILogger<ConfluenceClient> _logger;
    private bool _useApiV2;

    public ConfluenceClient(
        HttpClient httpClient,
        IOptions<ConfluenceOptions> options,
        IOptions<JiraOptions> jiraOptions,
        IOptions<ExportOptions> exportOptions,
        ConfluenceHtmlConverter htmlConverter,
        ILogger<ConfluenceClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _jiraOptions = jiraOptions?.Value ?? throw new ArgumentNullException(nameof(jiraOptions));
        _exportOptions = exportOptions?.Value ?? throw new ArgumentNullException(nameof(exportOptions));
        _htmlConverter = htmlConverter ?? throw new ArgumentNullException(nameof(htmlConverter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _useApiV2 = _options.AuthMode == AtlassianAuthMode.Cloud;
    }

    public async Task<ConfluenceFetchResult> FetchLinkedPagesAsync(
        IReadOnlyList<JiraIssueModel> jiraIssues,
        CancellationToken cancellationToken = default)
    {
        var result = new ConfluenceFetchResult();
        if (jiraIssues.Count == 0 || string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return result;
        }

        var baseUrl = AtlassianAuthHelper.NormalizeBaseUrl(_options.BaseUrl);
        var allowedSpaces = _options.AllowedSpaces
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var maxL2PerL1 = Math.Max(0, _options.MaxL2PagesPerL1);

        var visitedById = new Dictionary<string, ConfluencePageModel>(StringComparer.OrdinalIgnoreCase);
        var visitedBySpaceTitle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rawBodyById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var outgoingByL1Id = new Dictionary<string, IReadOnlyList<ConfluenceLinkReference>>(StringComparer.OrdinalIgnoreCase);
        var inProgressIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var l1Pages = new List<ConfluencePageModel>();
        var spaceCache = new SpaceCache();

        // 1. Fetch Level 1 pages referenced by Jira Remote Links, descriptions, and comments
        foreach (var issue in jiraIssues)
        {
            var l1Refs = CollectL1References(issue, baseUrl);
            foreach (var linkRef in l1Refs)
            {
                if (TryResolveExisting(linkRef, visitedById, visitedBySpaceTitle, out var existing))
                {
                    result.DeduplicatedHits++;
                    if (!existing.LinkedFromJiraKeys.Contains(issue.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.LinkedFromJiraKeys.Add(issue.Key);
                    }

                    continue;
                }

                if (allowedSpaces.Count > 0
                    && !string.IsNullOrWhiteSpace(linkRef.SpaceKey)
                    && !allowedSpaces.Contains(linkRef.SpaceKey))
                {
                    result.SkippedDisallowedSpaceLinks++;
                    continue;
                }

                if (linkRef.HasPageId && !inProgressIds.Add(linkRef.PageId!))
                {
                    result.DeduplicatedHits++;
                    continue;
                }

                try
                {
                    var fetched = await FetchPageAsync(baseUrl, linkRef, depth: 1, allowedSpaces, spaceCache, cancellationToken)
                        .ConfigureAwait(false);

                    if (fetched is null)
                    {
                        continue;
                    }

                    if (fetched.SkippedDisallowedSpace)
                    {
                        result.SkippedDisallowedSpaceLinks++;
                        continue;
                    }

                    var page = fetched.Page!;
                    if (visitedById.TryGetValue(page.PageId, out var duplicate))
                    {
                        result.DeduplicatedHits++;
                        if (!duplicate.LinkedFromJiraKeys.Contains(issue.Key, StringComparer.OrdinalIgnoreCase))
                        {
                            duplicate.LinkedFromJiraKeys.Add(issue.Key);
                        }

                        continue;
                    }

                    if (!page.LinkedFromJiraKeys.Contains(issue.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        page.LinkedFromJiraKeys.Add(issue.Key);
                    }

                    RegisterPage(page, fetched.RawBodyXhtml, visitedById, visitedBySpaceTitle, rawBodyById);
                    l1Pages.Add(page);

                    var outgoing = _htmlConverter.ExtractOutgoingLinks(fetched.RawBodyXhtml, baseUrl);
                    outgoingByL1Id[page.PageId] = outgoing;
                }
                finally
                {
                    if (linkRef.HasPageId)
                    {
                        inProgressIds.Remove(linkRef.PageId!);
                    }
                }
            }
        }

        // 2. Fetch Level 2 pages directly linked inside L1 pages (bounded by MaxL2PagesPerL1)
        foreach (var l1Page in l1Pages)
        {
            if (!outgoingByL1Id.TryGetValue(l1Page.PageId, out var outgoingRefs))
            {
                continue;
            }

            var l2FetchedForThisL1 = 0;

            foreach (var outgoing in outgoingRefs)
            {
                // Self-link cycle protection
                if (outgoing.HasPageId
                    && string.Equals(outgoing.PageId, l1Page.PageId, StringComparison.OrdinalIgnoreCase))
                {
                    result.DeduplicatedHits++;
                    continue;
                }

                if (outgoing.HasSpaceAndTitle
                    && string.Equals(outgoing.SpaceKey, l1Page.SpaceKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(outgoing.Title, l1Page.Title, StringComparison.OrdinalIgnoreCase))
                {
                    result.DeduplicatedHits++;
                    continue;
                }

                // Already fetched globally (either L1 or L2) -> deduplicate and link
                if (TryResolveExisting(outgoing, visitedById, visitedBySpaceTitle, out var existingPage))
                {
                    result.DeduplicatedHits++;
                    if (!l1Page.LinkedPageIds.Contains(existingPage.PageId, StringComparer.OrdinalIgnoreCase))
                    {
                        l1Page.LinkedPageIds.Add(existingPage.PageId);
                    }

                    continue;
                }

                if (l2FetchedForThisL1 >= maxL2PerL1)
                {
                    result.SkippedL2LimitLinks++;
                    continue;
                }

                if (allowedSpaces.Count > 0
                    && !string.IsNullOrWhiteSpace(outgoing.SpaceKey)
                    && !allowedSpaces.Contains(outgoing.SpaceKey))
                {
                    result.SkippedDisallowedSpaceLinks++;
                    continue;
                }

                var effectiveRef = outgoing;
                if (!effectiveRef.HasPageId && string.IsNullOrWhiteSpace(effectiveRef.SpaceKey))
                {
                    effectiveRef = effectiveRef with { SpaceKey = l1Page.SpaceKey };
                }

                if (effectiveRef.HasPageId && !inProgressIds.Add(effectiveRef.PageId!))
                {
                    result.DeduplicatedHits++;
                    continue;
                }

                try
                {
                    var fetched = await FetchPageAsync(baseUrl, effectiveRef, depth: 2, allowedSpaces, spaceCache, cancellationToken)
                        .ConfigureAwait(false);

                    if (fetched is null)
                    {
                        continue;
                    }

                    if (fetched.SkippedDisallowedSpace)
                    {
                        result.SkippedDisallowedSpaceLinks++;
                        continue;
                    }

                    var l2Page = fetched.Page!;
                    if (visitedById.TryGetValue(l2Page.PageId, out var alreadyVisited))
                    {
                        result.DeduplicatedHits++;
                        if (!l1Page.LinkedPageIds.Contains(alreadyVisited.PageId, StringComparer.OrdinalIgnoreCase))
                        {
                            l1Page.LinkedPageIds.Add(alreadyVisited.PageId);
                        }

                        continue;
                    }

                    RegisterPage(l2Page, fetched.RawBodyXhtml, visitedById, visitedBySpaceTitle, rawBodyById);
                    if (!l1Page.LinkedPageIds.Contains(l2Page.PageId, StringComparer.OrdinalIgnoreCase))
                    {
                        l1Page.LinkedPageIds.Add(l2Page.PageId);
                    }

                    l2FetchedForThisL1++;
                }
                finally
                {
                    if (effectiveRef.HasPageId)
                    {
                        inProgressIds.Remove(effectiveRef.PageId!);
                    }
                }
            }
        }

        // 3. Convert XHTML -> clean Markdown for all collected pages
        foreach (var page in visitedById.Values)
        {
            rawBodyById.TryGetValue(page.PageId, out var rawXhtml);

            Func<ConfluenceLinkReference, string?>? outOfScopeResolver = null;
            if (page.Depth >= 2)
            {
                outOfScopeResolver = linkRef =>
                {
                    // Resolve spaceKey relative to current page if omitted on <ri:page>
                    var candidate = !linkRef.HasPageId && string.IsNullOrWhiteSpace(linkRef.SpaceKey)
                        ? linkRef with { SpaceKey = page.SpaceKey }
                        : linkRef;

                    if (TryResolveExisting(candidate, visitedById, visitedBySpaceTitle, out _))
                    {
                        return null;
                    }

                    return !string.IsNullOrWhiteSpace(linkRef.Title)
                        ? linkRef.Title
                        : linkRef.PageId ?? "Strona";
                };
            }

            var converted = _htmlConverter.ConvertToMarkdown(rawXhtml, baseUrl, outOfScopeResolver);
            page.MarkdownBody = converted.Markdown;
            result.SkippedOutOfScopeLinks += converted.OutOfScopeLinkCount;
        }

        result.Pages.AddRange(visitedById.Values);

        _logger.LogInformation(
            "Fetched {PageCount} Confluence page(s) (deduplicated={Dedup}, skippedOutOfScope={OutOfScope}, skippedDisallowedSpace={DisallowedSpace}, skippedL2Limit={L2Limit}).",
            result.Pages.Count,
            result.DeduplicatedHits,
            result.SkippedOutOfScopeLinks,
            result.SkippedDisallowedSpaceLinks,
            result.SkippedL2LimitLinks);

        return result;
    }

    public Task<byte[]> DownloadAttachmentToMemoryAsync(
        string downloadUrl,
        CancellationToken cancellationToken = default)
    {
        return AtlassianAuthHelper.DownloadBytesToMemoryAsync(
            _httpClient,
            downloadUrl,
            _exportOptions.MaxAttachmentSizeBytes,
            ApplyAuth,
            cancellationToken);
    }

    private List<ConfluenceLinkReference> CollectL1References(JiraIssueModel issue, string confluenceBaseUrl)
    {
        var refs = new List<ConfluenceLinkReference>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRef(ConfluenceLinkReference r)
        {
            var key = r.HasPageId
                ? $"id:{r.PageId}"
                : $"st:{r.SpaceKey ?? ""}:{r.Title ?? ""}";
            if (seen.Add(key))
            {
                refs.Add(r);
            }
        }

        foreach (var remoteLink in issue.RemoteLinks)
        {
            var parsed = ConfluenceHtmlConverter.TryParseConfluenceUrl(remoteLink.Url, confluenceBaseUrl);
            if (parsed is not null)
            {
                AddRef(parsed);
            }
        }

        foreach (var r in ConfluenceHtmlConverter.ExtractConfluenceUrlsFromText(issue.Description, confluenceBaseUrl))
        {
            AddRef(r);
        }

        foreach (var comment in issue.Comments)
        {
            foreach (var r in ConfluenceHtmlConverter.ExtractConfluenceUrlsFromText(comment.Body, confluenceBaseUrl))
            {
                AddRef(r);
            }
        }

        return refs;
    }

    private async Task<FetchPageOutcome?> FetchPageAsync(
        string baseUrl,
        ConfluenceLinkReference linkRef,
        int depth,
        HashSet<string> allowedSpaces,
        SpaceCache spaceCache,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var attemptingV2 = _useApiV2;
            string? url;

            if (attemptingV2)
            {
                url = await BuildV2PageUrlAsync(baseUrl, linkRef, spaceCache, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                url = BuildV1ContentUrl(baseUrl, linkRef);
            }

            if (url is null)
            {
                return null;
            }

            using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Gone && !attemptingV2)
            {
                _logger.LogInformation(
                    "Confluence v1 endpoint returned HTTP 410 Gone; switching to REST API v2.");
                _useApiV2 = true;
                continue;
            }

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning(
                    "Unable to fetch Confluence page (HTTP {StatusCode}).",
                    (int)response.StatusCode);
                return null;
            }

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var root = doc.RootElement;
            JsonElement pageJson;

            if (linkRef.HasPageId)
            {
                pageJson = root;
            }
            else
            {
                if (!root.TryGetProperty("results", out var resultsEl)
                    || resultsEl.ValueKind != JsonValueKind.Array
                    || resultsEl.GetArrayLength() == 0)
                {
                    return null;
                }

                pageJson = resultsEl[0];
            }

            var pageId = TryGetString(pageJson, "id");
            if (string.IsNullOrWhiteSpace(pageId))
            {
                return null;
            }

            var spaceKey = TryGetNestedString(pageJson, "space", "key");
            var spaceId = TryGetString(pageJson, "spaceId");

            if (!string.IsNullOrWhiteSpace(spaceId) && !string.IsNullOrWhiteSpace(spaceKey))
            {
                spaceCache.Set(spaceId, spaceKey);
            }

            if (string.IsNullOrWhiteSpace(spaceKey) && !string.IsNullOrWhiteSpace(spaceId) && attemptingV2)
            {
                spaceKey = await ResolveSpaceKeyByIdAsync(baseUrl, spaceId, spaceCache, cancellationToken)
                    .ConfigureAwait(false);
            }

            spaceKey ??= linkRef.SpaceKey ?? string.Empty;

            if (allowedSpaces.Count > 0 && !allowedSpaces.Contains(spaceKey))
            {
                return new FetchPageOutcome(null, string.Empty, SkippedDisallowedSpace: true);
            }

            var title = TryGetString(pageJson, "title") ?? linkRef.Title ?? pageId;
            var rawBodyXhtml = TryGetNestedString(pageJson, "body", "storage", "value") ?? string.Empty;
            var author = TryGetNestedString(pageJson, "version", "by", "displayName")
                ?? TryGetNestedString(pageJson, "history", "createdBy", "displayName")
                ?? TryGetNestedString(pageJson, "version", "by", "username")
                ?? TryGetNestedString(pageJson, "version", "authorId")
                ?? TryGetString(pageJson, "authorId")
                ?? string.Empty;
            var lastUpdated = TryParseDate(
                TryGetNestedString(pageJson, "version", "when")
                ?? TryGetNestedString(pageJson, "version", "createdAt")
                ?? TryGetString(pageJson, "createdAt"));
            var webUi = TryGetNestedString(pageJson, "_links", "webui");
            var sourceUrl = !string.IsNullOrWhiteSpace(webUi)
                ? CombineUrl(baseUrl, webUi)
                : linkRef.RawUrl ?? string.Empty;

            var page = new ConfluencePageModel
            {
                PageId = pageId,
                SpaceKey = spaceKey,
                Title = title,
                Slug = CreateSlug(title),
                Depth = depth,
                SourceUrl = sourceUrl,
                Author = author,
                LastUpdated = lastUpdated
            };

            // Fetch comments
            var comments = await FetchCommentsAsync(baseUrl, pageId, cancellationToken).ConfigureAwait(false);
            page.Comments.AddRange(comments);

            // Fetch attachment metadata
            var attachments = await FetchAttachmentsAsync(baseUrl, pageId, cancellationToken).ConfigureAwait(false);
            page.Attachments.AddRange(attachments);

            return new FetchPageOutcome(page, rawBodyXhtml, SkippedDisallowedSpace: false);
        }
    }

    private async Task<List<ConfluenceCommentModel>> FetchCommentsAsync(
        string baseUrl,
        string pageId,
        CancellationToken cancellationToken)
    {
        var comments = new List<ConfluenceCommentModel>();

        try
        {
            while (true)
            {
                var attemptingV2 = _useApiV2;
                var url = attemptingV2
                    ? $"{baseUrl}/api/v2/pages/{Uri.EscapeDataString(pageId)}/footer-comments?body-format=storage&limit=50"
                    : $"{baseUrl}/rest/api/content/{Uri.EscapeDataString(pageId)}/child/comment?expand=body.storage,history,version&limit=50";

                using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Gone && !attemptingV2)
                {
                    _logger.LogInformation(
                        "Confluence v1 comments endpoint returned HTTP 410 Gone; switching to REST API v2.");
                    _useApiV2 = true;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return comments;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                {
                    return comments;
                }

                foreach (var item in results.EnumerateArray())
                {
                    var rawXhtml = TryGetNestedString(item, "body", "storage", "value") ?? string.Empty;
                    var converted = _htmlConverter.ConvertToMarkdown(rawXhtml, baseUrl);
                    var author = TryGetNestedString(item, "history", "createdBy", "displayName")
                        ?? TryGetNestedString(item, "version", "by", "displayName")
                        ?? TryGetNestedString(item, "version", "authorId")
                        ?? TryGetString(item, "authorId")
                        ?? string.Empty;
                    var created = TryParseDate(
                        TryGetNestedString(item, "history", "createdDate")
                        ?? TryGetNestedString(item, "version", "createdAt")
                        ?? TryGetString(item, "createdAt"));

                    comments.Add(new ConfluenceCommentModel
                    {
                        Id = TryGetString(item, "id") ?? string.Empty,
                        Author = author,
                        MarkdownBody = converted.Markdown,
                        Created = created
                    });
                }

                return comments;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "HTTP error fetching Confluence comments for page {PageId} (Status: {StatusCode}).",
                pageId,
                ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }

        return comments;
    }

    private async Task<List<ConfluenceAttachmentModel>> FetchAttachmentsAsync(
        string baseUrl,
        string pageId,
        CancellationToken cancellationToken)
    {
        var attachments = new List<ConfluenceAttachmentModel>();

        try
        {
            while (true)
            {
                var attemptingV2 = _useApiV2;
                var url = attemptingV2
                    ? $"{baseUrl}/api/v2/pages/{Uri.EscapeDataString(pageId)}/attachments?limit=50"
                    : $"{baseUrl}/rest/api/content/{Uri.EscapeDataString(pageId)}/child/attachment?limit=50";

                using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Gone && !attemptingV2)
                {
                    _logger.LogInformation(
                        "Confluence v1 attachments endpoint returned HTTP 410 Gone; switching to REST API v2.");
                    _useApiV2 = true;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return attachments;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                {
                    return attachments;
                }

                foreach (var item in results.EnumerateArray())
                {
                    var fileName = TryGetString(item, "title");
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        continue;
                    }

                    // Support both API v2 (top-level mediaType/fileSize/downloadLink)
                    // and API v1 (metadata.mediaType / extensions.fileSize / _links.download).
                    var mimeType = TryGetString(item, "mediaType")
                        ?? TryGetNestedString(item, "metadata", "mediaType")
                        ?? string.Empty;

                    var sizeBytes = 0L;
                    if (item.TryGetProperty("fileSize", out var v2SizeEl) && v2SizeEl.TryGetInt64(out var v2Size))
                    {
                        sizeBytes = v2Size;
                    }
                    else if (item.TryGetProperty("extensions", out var extEl)
                        && extEl.ValueKind == JsonValueKind.Object
                        && extEl.TryGetProperty("fileSize", out var v1SizeEl)
                        && v1SizeEl.TryGetInt64(out var v1Size))
                    {
                        sizeBytes = v1Size;
                    }

                    var downloadPath = TryGetString(item, "downloadLink")
                        ?? TryGetNestedString(item, "_links", "download")
                        ?? string.Empty;
                    var downloadUrl = !string.IsNullOrWhiteSpace(downloadPath)
                        ? CombineUrl(baseUrl, downloadPath)
                        : string.Empty;

                    attachments.Add(new ConfluenceAttachmentModel
                    {
                        Id = TryGetString(item, "id") ?? string.Empty,
                        FileName = fileName,
                        MimeType = mimeType,
                        SizeBytes = sizeBytes,
                        DownloadUrl = downloadUrl,
                        IsImage = AtlassianAuthHelper.IsSupportedImageExtension(
                            fileName,
                            _exportOptions.SupportedImageExtensions)
                    });
                }

                return attachments;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "HTTP error fetching Confluence attachments for page {PageId} (Status: {StatusCode}).",
                pageId,
                ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }

        return attachments;
    }

    private async Task<string?> BuildV2PageUrlAsync(
        string baseUrl,
        ConfluenceLinkReference linkRef,
        SpaceCache spaceCache,
        CancellationToken cancellationToken)
    {
        if (linkRef.HasPageId)
        {
            return $"{baseUrl}/api/v2/pages/{Uri.EscapeDataString(linkRef.PageId!)}?body-format=storage";
        }

        if (linkRef.HasSpaceAndTitle)
        {
            var spaceId = await ResolveSpaceIdByKeyAsync(baseUrl, linkRef.SpaceKey!, spaceCache, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(spaceId))
            {
                return null;
            }

            return $"{baseUrl}/api/v2/pages?space-id={Uri.EscapeDataString(spaceId)}&title={Uri.EscapeDataString(linkRef.Title!)}&body-format=storage";
        }

        return null;
    }

    private async Task<string?> ResolveSpaceIdByKeyAsync(
        string baseUrl,
        string spaceKey,
        SpaceCache spaceCache,
        CancellationToken cancellationToken)
    {
        if (spaceCache.TryGetId(spaceKey, out var cachedId))
        {
            return cachedId;
        }

        var url = $"{baseUrl}/api/v2/spaces?keys={Uri.EscapeDataString(spaceKey)}";
        try
        {
            using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Unable to resolve Confluence spaceId for key (HTTP {StatusCode}).",
                    (int)response.StatusCode);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array
                || results.GetArrayLength() == 0)
            {
                return null;
            }

            var first = results[0];
            var id = TryGetString(first, "id");
            var key = TryGetString(first, "key") ?? spaceKey;
            if (!string.IsNullOrWhiteSpace(id))
            {
                spaceCache.Set(id, key);
                return id;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "HTTP error resolving Confluence spaceId (Status: {StatusCode}).",
                ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }

        return null;
    }

    private async Task<string?> ResolveSpaceKeyByIdAsync(
        string baseUrl,
        string spaceId,
        SpaceCache spaceCache,
        CancellationToken cancellationToken)
    {
        if (spaceCache.TryGetKey(spaceId, out var cachedKey))
        {
            return cachedKey;
        }

        var url = $"{baseUrl}/api/v2/spaces/{Uri.EscapeDataString(spaceId)}";
        try
        {
            using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Unable to resolve Confluence spaceKey for spaceId (HTTP {StatusCode}).",
                    (int)response.StatusCode);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var key = TryGetString(doc.RootElement, "key");
            if (!string.IsNullOrWhiteSpace(key))
            {
                spaceCache.Set(spaceId, key);
                return key;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "HTTP error resolving Confluence spaceKey (Status: {StatusCode}).",
                ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }

        return null;
    }

    private static string? BuildV1ContentUrl(string baseUrl, ConfluenceLinkReference linkRef)
    {
        const string expand = "body.storage,space,version,history";

        if (linkRef.HasPageId)
        {
            return $"{baseUrl}/rest/api/content/{Uri.EscapeDataString(linkRef.PageId!)}?expand={expand}";
        }

        if (linkRef.HasSpaceAndTitle)
        {
            return $"{baseUrl}/rest/api/content?spaceKey={Uri.EscapeDataString(linkRef.SpaceKey!)}&title={Uri.EscapeDataString(linkRef.Title!)}&expand={expand}";
        }

        return null;
    }

    private static void RegisterPage(
        ConfluencePageModel page,
        string rawBodyXhtml,
        Dictionary<string, ConfluencePageModel> visitedById,
        Dictionary<string, string> visitedBySpaceTitle,
        Dictionary<string, string> rawBodyById)
    {
        visitedById[page.PageId] = page;
        rawBodyById[page.PageId] = rawBodyXhtml;

        if (!string.IsNullOrWhiteSpace(page.SpaceKey) && !string.IsNullOrWhiteSpace(page.Title))
        {
            visitedBySpaceTitle[$"{page.SpaceKey}:{page.Title}"] = page.PageId;
        }
    }

    private static bool TryResolveExisting(
        ConfluenceLinkReference linkRef,
        Dictionary<string, ConfluencePageModel> visitedById,
        Dictionary<string, string> visitedBySpaceTitle,
        out ConfluencePageModel page)
    {
        if (linkRef.HasPageId && visitedById.TryGetValue(linkRef.PageId!, out page!))
        {
            return true;
        }

        if (linkRef.HasSpaceAndTitle
            && visitedBySpaceTitle.TryGetValue($"{linkRef.SpaceKey}:{linkRef.Title}", out var id)
            && visitedById.TryGetValue(id, out page!))
        {
            return true;
        }

        page = null!;
        return false;
    }

    private async Task<HttpResponseMessage> SendGetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(request);
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyAuth(HttpRequestMessage request)
    {
        var useJiraFallback = _options.AuthMode == _jiraOptions.AuthMode;
        var email = !string.IsNullOrWhiteSpace(_options.Email)
            ? _options.Email
            : useJiraFallback ? _jiraOptions.Email : null;
        var apiToken = !string.IsNullOrWhiteSpace(_options.ApiToken)
            ? _options.ApiToken
            : useJiraFallback ? _jiraOptions.ApiToken : null;
        var pat = !string.IsNullOrWhiteSpace(_options.PersonalAccessToken)
            ? _options.PersonalAccessToken
            : useJiraFallback ? _jiraOptions.PersonalAccessToken : null;

        AtlassianAuthHelper.ApplyAuthorizationHeader(
            request,
            _options.AuthMode,
            email,
            apiToken,
            pat,
            "Confluence");
    }

    private static string CombineUrl(string baseUrl, string relativeOrAbsolute)
    {
        // Check HTTP/HTTPS explicitly because on Linux Uri.TryCreate("/path", UriKind.Absolute)
        // succeeds by treating leading '/' as a file:// URI.
        if (Uri.TryCreate(relativeOrAbsolute, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return relativeOrAbsolute;
        }

        return $"{baseUrl.TrimEnd('/')}/{relativeOrAbsolute.TrimStart('/')}";
    }

    internal static string CreateSlug(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "page";
        }

        var normalized = title.Trim().ToLowerInvariant()
            .Replace('ą', 'a').Replace('ć', 'c').Replace('ę', 'e')
            .Replace('ł', 'l').Replace('ń', 'n').Replace('ó', 'o')
            .Replace('ś', 's').Replace('ź', 'z').Replace('ż', 'z')
            .Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        }

        var slug = MultipleDashesRegex().Replace(sb.ToString(), "-").Trim('-');
        if (slug.Length > 60)
        {
            slug = slug[..60].Trim('-');
        }

        return string.IsNullOrEmpty(slug) ? "page" : slug;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static string? TryGetNestedString(JsonElement element, string prop1, string prop2)
    {
        return element.TryGetProperty(prop1, out var obj) && obj.ValueKind == JsonValueKind.Object
            ? TryGetString(obj, prop2)
            : null;
    }

    private static string? TryGetNestedString(JsonElement element, string prop1, string prop2, string prop3)
    {
        return element.TryGetProperty(prop1, out var obj1)
            && obj1.ValueKind == JsonValueKind.Object
            && obj1.TryGetProperty(prop2, out var obj2)
            && obj2.ValueKind == JsonValueKind.Object
                ? TryGetString(obj2, prop3)
                : null;
    }

    private static DateTimeOffset? TryParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(raw, out var dto) ? dto : null;
    }

    private sealed record FetchPageOutcome(
        ConfluencePageModel? Page,
        string RawBodyXhtml,
        bool SkippedDisallowedSpace);

    private sealed class SpaceCache
    {
        private readonly Dictionary<string, string> _idToKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _keyToId = new(StringComparer.OrdinalIgnoreCase);

        public void Set(string spaceId, string spaceKey)
        {
            _idToKey[spaceId] = spaceKey;
            _keyToId[spaceKey] = spaceId;
        }

        public bool TryGetKey(string spaceId, out string spaceKey) =>
            _idToKey.TryGetValue(spaceId, out spaceKey!);

        public bool TryGetId(string spaceKey, out string spaceId) =>
            _keyToId.TryGetValue(spaceKey, out spaceId!);
    }

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex MultipleDashesRegex();
}
