using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraConnector.Cli.Atlassian;

/// <summary>
/// Jira REST API v2 client supporting Cloud (Basic Auth + 410 Gone fallback to /search/jql)
/// and Data Center (Bearer PAT).
/// </summary>
public sealed class JiraClient : IJiraClient
{
    private static readonly string[] BaseFields =
    [
        "summary",
        "description",
        "status",
        "issuetype",
        "priority",
        "reporter",
        "comment",
        "attachment",
        "created",
        "updated"
    ];

    private readonly HttpClient _httpClient;
    private readonly JiraOptions _options;
    private readonly ExportOptions _exportOptions;
    private readonly ILogger<JiraClient> _logger;

    private bool _useEnhancedJqlEndpoint;

    public JiraClient(
        HttpClient httpClient,
        IOptions<JiraOptions> options,
        IOptions<ExportOptions> exportOptions,
        ILogger<JiraClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _exportOptions = exportOptions?.Value ?? throw new ArgumentNullException(nameof(exportOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(
        string? jqlOverride = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = ValidateAndGetBaseUrl();
        var jql = string.IsNullOrWhiteSpace(jqlOverride) ? _options.DefaultJql : jqlOverride.Trim();
        var maxResults = _options.MaxResultsPerPage > 0 ? _options.MaxResultsPerPage : 50;
        var fields = BuildFieldsList();
        var fieldsCsv = string.Join(',', fields);

        var issues = new List<JiraIssueModel>();
        var startAt = 0;
        string? nextPageToken = null;

        while (true)
        {
            var url = BuildSearchUrl(baseUrl, jql, startAt, maxResults, fieldsCsv, nextPageToken);
            using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Gone
                && _options.AuthMode == AtlassianAuthMode.Cloud
                && !_useEnhancedJqlEndpoint)
            {
                _logger.LogInformation(
                    "Jira Cloud returned HTTP 410 Gone for /rest/api/2/search; switching to /rest/api/2/search/jql.");
                _useEnhancedJqlEndpoint = true;
                continue;
            }

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var root = doc.RootElement;
            if (!root.TryGetProperty("issues", out var issuesElement) || issuesElement.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var batchCount = 0;
            foreach (var issueElement in issuesElement.EnumerateArray())
            {
                var model = MapIssue(issueElement);
                if (model is null)
                {
                    continue;
                }

                issues.Add(model);
                batchCount++;
            }

            if (batchCount == 0)
            {
                break;
            }

            if (_useEnhancedJqlEndpoint)
            {
                var isLast = root.TryGetProperty("isLast", out var isLastProp)
                    && isLastProp.ValueKind == JsonValueKind.True;

                if (isLast)
                {
                    break;
                }

                var newToken = TryGetString(root, "nextPageToken");
                if (!string.IsNullOrEmpty(newToken))
                {
                    nextPageToken = newToken;
                    continue;
                }

                // Fallback if /search/jql returns startAt/total instead of nextPageToken
                if (root.TryGetProperty("total", out var totalEl) && totalEl.TryGetInt32(out var jqlTotal))
                {
                    startAt += batchCount;
                    if (startAt >= jqlTotal)
                    {
                        break;
                    }

                    continue;
                }

                break;
            }
            else
            {
                var total = root.TryGetProperty("total", out var totalEl) && totalEl.TryGetInt32(out var t)
                    ? t
                    : batchCount;

                startAt += batchCount;
                if (startAt >= total)
                {
                    break;
                }
            }
        }

        // Fetch remote links for each issue so Confluence L1 traversal can discover them
        foreach (var issue in issues)
        {
            var remoteLinks = await FetchRemoteLinksAsync(baseUrl, issue.Key, cancellationToken)
                .ConfigureAwait(false);
            issue.RemoteLinks.AddRange(remoteLinks);
        }

        _logger.LogInformation("Fetched {IssueCount} Jira issue(s).", issues.Count);
        return issues;
    }

    public Task<byte[]> DownloadAttachmentToMemoryAsync(
        string contentUrl,
        CancellationToken cancellationToken = default)
    {
        return AtlassianAuthHelper.DownloadBytesToMemoryAsync(
            _httpClient,
            contentUrl,
            _exportOptions.MaxAttachmentSizeBytes,
            ApplyAuth,
            cancellationToken);
    }

    public async Task UpdateIssueDescriptionAsync(
        string issueKey,
        string jiraWikiDescription,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueKey);
        var baseUrl = ValidateAndGetBaseUrl();
        var url = $"{baseUrl}/rest/api/2/issue/{Uri.EscapeDataString(issueKey)}";

        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = JsonContent.Create(new
            {
                fields = new
                {
                    description = jiraWikiDescription
                }
            })
        };
        ApplyAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Updated description for Jira issue {IssueKey}.", issueKey);
    }

    public async Task AddCommentAsync(
        string issueKey,
        string jiraWikiComment,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueKey);
        var baseUrl = ValidateAndGetBaseUrl();
        var url = $"{baseUrl}/rest/api/2/issue/{Uri.EscapeDataString(issueKey)}/comment";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new
            {
                body = jiraWikiComment
            })
        };
        ApplyAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Added comment to Jira issue {IssueKey}.", issueKey);
    }

    private async Task<List<JiraRemoteLinkModel>> FetchRemoteLinksAsync(
        string baseUrl,
        string issueKey,
        CancellationToken cancellationToken)
    {
        var links = new List<JiraRemoteLinkModel>();
        var url = $"{baseUrl}/rest/api/2/issue/{Uri.EscapeDataString(issueKey)}/remotelink";

        try
        {
            using var response = await SendGetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning(
                    "Unable to fetch remote links for Jira issue {IssueKey} (HTTP {StatusCode}).",
                    issueKey,
                    (int)response.StatusCode);
                return links;
            }

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return links;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("object", out var obj) || obj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var linkUrl = TryGetString(obj, "url");
                if (string.IsNullOrWhiteSpace(linkUrl))
                {
                    continue;
                }

                var id = item.TryGetProperty("id", out var idEl)
                    ? idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString() : idEl.GetString() ?? string.Empty
                    : string.Empty;

                var applicationType = item.TryGetProperty("application", out var appEl)
                    && appEl.ValueKind == JsonValueKind.Object
                        ? TryGetString(appEl, "type")
                        : null;

                links.Add(new JiraRemoteLinkModel
                {
                    Id = id,
                    Title = TryGetString(obj, "title") ?? string.Empty,
                    Url = linkUrl,
                    Relationship = TryGetString(item, "relationship"),
                    ApplicationType = applicationType
                });
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "HTTP error fetching remote links for Jira issue {IssueKey} (Status: {StatusCode}).",
                issueKey,
                ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }

        return links;
    }

    private JiraIssueModel? MapIssue(JsonElement element)
    {
        var key = TryGetString(element, "key");
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var id = TryGetString(element, "id") ?? string.Empty;
        if (!element.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
        {
            return new JiraIssueModel
            {
                Key = key,
                Id = id,
                Summary = string.Empty
            };
        }

        var acceptanceCriteria = ExtractAcceptanceCriteria(fields);

        var model = new JiraIssueModel
        {
            Key = key,
            Id = id,
            Summary = TryGetString(fields, "summary") ?? string.Empty,
            Description = TryGetString(fields, "description") ?? string.Empty,
            AcceptanceCriteria = acceptanceCriteria,
            Status = TryGetNestedString(fields, "status", "name") ?? string.Empty,
            IssueType = TryGetNestedString(fields, "issuetype", "name") ?? string.Empty,
            Priority = TryGetNestedString(fields, "priority", "name") ?? string.Empty,
            Reporter = TryGetUserDisplayName(fields, "reporter"),
            Created = TryGetDateTimeOffset(fields, "created"),
            Updated = TryGetDateTimeOffset(fields, "updated")
        };

        if (fields.TryGetProperty("comment", out var commentContainer)
            && commentContainer.ValueKind == JsonValueKind.Object
            && commentContainer.TryGetProperty("comments", out var commentsArray)
            && commentsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in commentsArray.EnumerateArray())
            {
                model.Comments.Add(new JiraCommentModel
                {
                    Id = TryGetString(c, "id") ?? string.Empty,
                    Author = TryGetUserDisplayName(c, "author"),
                    Body = TryGetString(c, "body") ?? string.Empty,
                    Created = TryGetDateTimeOffset(c, "created"),
                    Updated = TryGetDateTimeOffset(c, "updated")
                });
            }
        }

        if (fields.TryGetProperty("attachment", out var attachmentsArray)
            && attachmentsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in attachmentsArray.EnumerateArray())
            {
                var fileName = TryGetString(att, "filename");
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var sizeBytes = att.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s)
                    ? s
                    : 0L;

                model.Attachments.Add(new JiraAttachmentModel
                {
                    Id = TryGetString(att, "id") ?? string.Empty,
                    FileName = fileName,
                    MimeType = TryGetString(att, "mimeType") ?? string.Empty,
                    SizeBytes = sizeBytes,
                    ContentUrl = TryGetString(att, "content") ?? string.Empty,
                    IsImage = AtlassianAuthHelper.IsSupportedImageExtension(
                        fileName,
                        _exportOptions.SupportedImageExtensions)
                });
            }
        }

        return model;
    }

    private string? ExtractAcceptanceCriteria(JsonElement fields)
    {
        if (string.IsNullOrWhiteSpace(_options.AcceptanceCriteriaFieldId))
        {
            return null;
        }

        if (!fields.TryGetProperty(_options.AcceptanceCriteriaFieldId, out var acElement))
        {
            return null;
        }

        return acElement.ValueKind switch
        {
            JsonValueKind.String => acElement.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => acElement.GetRawText()
        };
    }

    private string[] BuildFieldsList()
    {
        if (string.IsNullOrWhiteSpace(_options.AcceptanceCriteriaFieldId))
        {
            return BaseFields;
        }

        return [.. BaseFields, _options.AcceptanceCriteriaFieldId.Trim()];
    }

    private string BuildSearchUrl(
        string baseUrl,
        string jql,
        int startAt,
        int maxResults,
        string fieldsCsv,
        string? nextPageToken)
    {
        var path = _useEnhancedJqlEndpoint ? "/rest/api/2/search/jql" : "/rest/api/2/search";
        var encodedJql = Uri.EscapeDataString(jql);
        var encodedFields = Uri.EscapeDataString(fieldsCsv);

        if (_useEnhancedJqlEndpoint)
        {
            var tokenPart = !string.IsNullOrEmpty(nextPageToken)
                ? $"&nextPageToken={Uri.EscapeDataString(nextPageToken)}"
                : startAt > 0
                    ? $"&startAt={startAt}"
                    : string.Empty;
            return $"{baseUrl}{path}?jql={encodedJql}&maxResults={maxResults}&fields={encodedFields}{tokenPart}";
        }

        return $"{baseUrl}{path}?jql={encodedJql}&startAt={startAt}&maxResults={maxResults}&fields={encodedFields}";
    }

    private async Task<HttpResponseMessage> SendGetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(request);
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyAuth(HttpRequestMessage request)
    {
        AtlassianAuthHelper.ApplyAuthorizationHeader(
            request,
            _options.AuthMode,
            _options.Email,
            _options.ApiToken,
            _options.PersonalAccessToken,
            "Jira");
    }

    private string ValidateAndGetBaseUrl()
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            throw new InvalidOperationException("Jira BaseUrl is not configured.");
        }

        return AtlassianAuthHelper.NormalizeBaseUrl(_options.BaseUrl);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static string? TryGetNestedString(JsonElement element, string objectName, string propertyName)
    {
        return element.TryGetProperty(objectName, out var obj) && obj.ValueKind == JsonValueKind.Object
            ? TryGetString(obj, propertyName)
            : null;
    }

    private static string TryGetUserDisplayName(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var userObj) || userObj.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        return TryGetString(userObj, "displayName")
            ?? TryGetString(userObj, "name")
            ?? TryGetString(userObj, "accountId")
            ?? string.Empty;
    }

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement element, string propertyName)
    {
        var raw = TryGetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(raw, out var dto) ? dto : null;
    }
}
