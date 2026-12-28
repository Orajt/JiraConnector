using System.Net;
using System.Text;
using JiraConnector.Cli.Atlassian;
using JiraConnector.Cli.Models.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.Atlassian;

public sealed class JiraClientTests
{
    [Fact]
    public async Task FetchIssuesAsync_Cloud_UsesBasicAuthAndMapsAllFieldsAndRemoteLinks()
    {
        const string searchJson = """
            {
              "startAt": 0,
              "maxResults": 50,
              "total": 1,
              "issues": [
                {
                  "id": "1001",
                  "key": "FIN-42",
                  "fields": {
                    "summary": "Nowy formularz wniosku",
                    "description": "Opis zadania",
                    "customfield_10100": "AC: walidacja pol",
                    "status": { "name": "ToRefinement" },
                    "issuetype": { "name": "Story" },
                    "priority": { "name": "High" },
                    "reporter": { "displayName": "Jan Kowalski" },
                    "created": "2026-01-10T09:00:00+01:00",
                    "updated": "2026-01-12T12:30:00+01:00",
                    "comment": {
                      "comments": [
                        {
                          "id": "2001",
                          "author": { "displayName": "Anna Nowak" },
                          "body": "Komentarz testowy",
                          "created": "2026-01-11T10:00:00+01:00"
                        }
                      ]
                    },
                    "attachment": [
                      {
                        "id": "3001",
                        "filename": "mockup.png",
                        "mimeType": "image/png",
                        "size": 1234,
                        "content": "https://example.atlassian.net/rest/api/2/attachment/content/3001"
                      },
                      {
                        "id": "3002",
                        "filename": "spec.pdf",
                        "mimeType": "application/pdf",
                        "size": 5678,
                        "content": "https://example.atlassian.net/rest/api/2/attachment/content/3002"
                      }
                    ]
                  }
                }
              ]
            }
            """;

        const string remoteLinksJson = """
            [
              {
                "id": 9001,
                "relationship": "Wiki Page",
                "application": { "type": "com.atlassian.confluence" },
                "object": {
                  "url": "https://example.atlassian.net/wiki/spaces/FIN/pages/12345/Spec",
                  "title": "Specyfikacja"
                }
              }
            ]
            """;

        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/remotelink", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse(remoteLinksJson);
            }

            return StubHttpMessageHandler.JsonResponse(searchJson);
        });

        var options = new JiraOptions
        {
            BaseUrl = "https://example.atlassian.net",
            AuthMode = AtlassianAuthMode.Cloud,
            Email = "bot@example.gov.pl",
            ApiToken = "dummy-token-123",
            AcceptanceCriteriaFieldId = "customfield_10100"
        };

        var client = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions()),
            NullLogger<JiraClient>.Instance);

        var issues = await client.FetchIssuesAsync();

        Assert.Single(issues);
        var issue = issues[0];
        Assert.Equal("FIN-42", issue.Key);
        Assert.Equal("Nowy formularz wniosku", issue.Summary);
        Assert.Equal("Opis zadania", issue.Description);
        Assert.Equal("AC: walidacja pol", issue.AcceptanceCriteria);
        Assert.Equal("ToRefinement", issue.Status);
        Assert.Equal("Story", issue.IssueType);
        Assert.Equal("High", issue.Priority);
        Assert.Equal("Jan Kowalski", issue.Reporter);
        Assert.Single(issue.Comments);
        Assert.Equal("Anna Nowak", issue.Comments[0].Author);
        Assert.Equal(2, issue.Attachments.Count);
        Assert.True(issue.Attachments[0].IsImage);
        Assert.False(issue.Attachments[1].IsImage);
        Assert.Single(issue.RemoteLinks);
        Assert.Equal("Specyfikacja", issue.RemoteLinks[0].Title);

        var firstReq = handler.Requests[0];
        var expectedBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("bot@example.gov.pl:dummy-token-123"));
        Assert.Equal("Basic", firstReq.AuthScheme);
        Assert.Equal(expectedBasic, firstReq.AuthParameter);
        Assert.Contains("customfield_10100", Uri.UnescapeDataString(firstReq.Uri.Query));
        Assert.Contains("ToRefinement", Uri.UnescapeDataString(firstReq.Uri.Query));
        Assert.Contains("To Do", Uri.UnescapeDataString(firstReq.Uri.Query));
        Assert.Contains("Do zrobienia", Uri.UnescapeDataString(firstReq.Uri.Query));
    }

    [Fact]
    public async Task FetchIssuesAsync_Cloud_FallsBackToSearchJqlOn410GoneAndPaginatesWithNextPageToken()
    {
        const string page1Json = """
            {
              "isLast": false,
              "nextPageToken": "tok-2",
              "issues": [
                { "id": "1", "key": "FIN-1", "fields": { "summary": "Pierwsze" } }
              ]
            }
            """;

        const string page2Json = """
            {
              "isLast": true,
              "issues": [
                { "id": "2", "key": "FIN-2", "fields": { "summary": "Drugie" } }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/rest/api/2/search")
            {
                return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.Gone);
            }

            if (path == "/rest/api/2/search/jql")
            {
                return query.Contains("nextPageToken=tok-2", StringComparison.Ordinal)
                    ? StubHttpMessageHandler.JsonResponse(page2Json)
                    : StubHttpMessageHandler.JsonResponse(page1Json);
            }

            if (path.EndsWith("/remotelink", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("[]");
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var options = new JiraOptions
        {
            BaseUrl = "https://example.atlassian.net",
            AuthMode = AtlassianAuthMode.Cloud,
            Email = "bot@example.gov.pl",
            ApiToken = "dummy-token"
        };

        var client = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions()),
            NullLogger<JiraClient>.Instance);

        var issues = await client.FetchIssuesAsync("status = \"ToDo\"");

        Assert.Equal(2, issues.Count);
        Assert.Equal(["FIN-1", "FIN-2"], issues.Select(i => i.Key).ToArray());
        Assert.Equal("/rest/api/2/search", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/rest/api/2/search/jql", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("/rest/api/2/search/jql", handler.Requests[2].Uri.AbsolutePath);
        Assert.Contains("nextPageToken=tok-2", handler.Requests[2].Uri.Query);
    }

    [Fact]
    public async Task FetchIssuesAsync_Cloud_SearchJqlFallbackWithoutNextPageTokenPaginatesWithStartAt()
    {
        const string page1Json = """
            {
              "isLast": false,
              "startAt": 0,
              "total": 2,
              "issues": [
                { "id": "1", "key": "FIN-10", "fields": { "summary": "Pierwsze" } }
              ]
            }
            """;

        const string page2Json = """
            {
              "isLast": true,
              "startAt": 1,
              "total": 2,
              "issues": [
                { "id": "2", "key": "FIN-11", "fields": { "summary": "Drugie" } }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/rest/api/2/search")
            {
                return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.Gone);
            }

            if (path == "/rest/api/2/search/jql")
            {
                return query.Contains("startAt=1", StringComparison.Ordinal)
                    ? StubHttpMessageHandler.JsonResponse(page2Json)
                    : StubHttpMessageHandler.JsonResponse(page1Json);
            }

            if (path.EndsWith("/remotelink", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("[]");
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var options = new JiraOptions
        {
            BaseUrl = "https://example.atlassian.net",
            AuthMode = AtlassianAuthMode.Cloud,
            Email = "bot@example.gov.pl",
            ApiToken = "dummy-token"
        };

        var client = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions()),
            NullLogger<JiraClient>.Instance);

        var issues = await client.FetchIssuesAsync("status = \"ToDo\"");

        Assert.Equal(2, issues.Count);
        Assert.Equal(["FIN-10", "FIN-11"], issues.Select(i => i.Key).ToArray());
        Assert.Equal("/rest/api/2/search", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/rest/api/2/search/jql", handler.Requests[1].Uri.AbsolutePath);
        Assert.DoesNotContain("startAt=", handler.Requests[1].Uri.Query);
        Assert.Equal("/rest/api/2/search/jql", handler.Requests[2].Uri.AbsolutePath);
        Assert.Contains("startAt=1", handler.Requests[2].Uri.Query);
    }

    [Fact]
    public async Task FetchIssuesAsync_DataCenter_UsesBearerPat()
    {
        var handler = new StubHttpMessageHandler(req =>
            StubHttpMessageHandler.JsonResponse("""{ "startAt": 0, "total": 0, "issues": [] }"""));

        var options = new JiraOptions
        {
            BaseUrl = "https://jira.internal.gov.pl",
            AuthMode = AtlassianAuthMode.DataCenter,
            PersonalAccessToken = "pat-secret-xyz"
        };

        var client = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions()),
            NullLogger<JiraClient>.Instance);

        var issues = await client.FetchIssuesAsync();

        Assert.Empty(issues);
        Assert.Single(handler.Requests);
        Assert.Equal("Bearer", handler.Requests[0].AuthScheme);
        Assert.Equal("pat-secret-xyz", handler.Requests[0].AuthParameter);
    }

    [Fact]
    public async Task DownloadAttachmentToMemoryAsync_RespectsMaxSizeLimit()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.BytesResponse(payload));

        var options = new JiraOptions
        {
            BaseUrl = "https://jira.internal.gov.pl",
            AuthMode = AtlassianAuthMode.DataCenter,
            PersonalAccessToken = "pat-secret"
        };

        var okClient = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions { MaxAttachmentSizeBytes = 100 }),
            NullLogger<JiraClient>.Instance);

        var downloaded = await okClient.DownloadAttachmentToMemoryAsync("https://jira.internal.gov.pl/att/1");
        Assert.Equal(payload, downloaded);

        var strictClient = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions { MaxAttachmentSizeBytes = 4 }),
            NullLogger<JiraClient>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            strictClient.DownloadAttachmentToMemoryAsync("https://jira.internal.gov.pl/att/1"));
    }

    [Fact]
    public async Task UpdateIssueDescriptionAndAddComment_SendExpectedHttpRequests()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse("{}"));
        var options = new JiraOptions
        {
            BaseUrl = "https://jira.internal.gov.pl",
            AuthMode = AtlassianAuthMode.DataCenter,
            PersonalAccessToken = "pat-secret"
        };

        var client = new JiraClient(
            new HttpClient(handler),
            Options.Create(options),
            Options.Create(new ExportOptions()),
            NullLogger<JiraClient>.Instance);

        await client.UpdateIssueDescriptionAsync("FIN-7", "h1. Opis");
        await client.AddCommentAsync("FIN-7", "Gotowe do sprintu");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Put, handler.Requests[0].Method);
        Assert.Equal("/rest/api/2/issue/FIN-7", handler.Requests[0].Uri.AbsolutePath);
        Assert.Contains("h1. Opis", handler.Requests[0].Body);

        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("/rest/api/2/issue/FIN-7/comment", handler.Requests[1].Uri.AbsolutePath);
        Assert.Contains("Gotowe do sprintu", handler.Requests[1].Body);
    }
}
