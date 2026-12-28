using System.Net;
using JiraConnector.Cli.Atlassian;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.Atlassian;

public sealed class ConfluenceDeduplicationTests
{
    private const string BaseUrl = "https://example.atlassian.net/wiki";

    [Fact]
    public async Task FetchLinkedPagesAsync_DeduplicatesSharedPageIdAcrossMultipleIssues()
    {
        var fetchCounts = new Dictionary<string, int>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/child/comment", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/child/attachment", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [] }""");
            }

            if (path.EndsWith("/rest/api/content/100", StringComparison.OrdinalIgnoreCase))
            {
                fetchCounts["100"] = fetchCounts.GetValueOrDefault("100") + 1;
                return StubHttpMessageHandler.JsonResponse(PageJson("100", "FIN", "Wspolna strona", "<p>Tresc</p>"));
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var client = CreateClient(handler);

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-1",
                Summary = "Zadanie 1",
                RemoteLinks =
                [
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/spaces/FIN/pages/100/Wspolna-strona",
                        Title = "Wspolna"
                    }
                ]
            },
            new()
            {
                Key = "FIN-2",
                Summary = "Zadanie 2",
                Description = $"Zobacz szczegoly: {BaseUrl}/spaces/FIN/pages/100/Wspolna-strona"
            }
        };

        var result = await client.FetchLinkedPagesAsync(issues);

        Assert.Single(result.Pages);
        Assert.Equal(1, fetchCounts["100"]);
        Assert.Equal(1, result.DeduplicatedHits);
        Assert.Equal(["FIN-1", "FIN-2"], result.Pages[0].LinkedFromJiraKeys);
    }

    [Fact]
    public async Task FetchLinkedPagesAsync_ProtectsAgainstCyclesAndReplacesLinksDeeperThanL2()
    {
        var pages = new Dictionary<string, string>
        {
            ["100"] = PageJson(
                "100",
                "FIN",
                "Strona L1",
                $"""
                <p>Link do L2: <a href="{BaseUrl}/spaces/FIN/pages/200/Strona-L2">Strona L2</a></p>
                <p>Link do siebie: <a href="{BaseUrl}/spaces/FIN/pages/100/Strona-L1">Strona L1</a></p>
                """),
            ["200"] = PageJson(
                "200",
                "FIN",
                "Strona L2",
                $"""
                <p>Powrot do L1: <a href="{BaseUrl}/spaces/FIN/pages/100/Strona-L1">Strona L1</a></p>
                <p>Glebsza strona: <a href="{BaseUrl}/spaces/FIN/pages/300/Strona-L3">Strona L3</a></p>
                """),
            ["300"] = PageJson("300", "FIN", "Strona L3", "<p>Nie powinno sie pobrac</p>")
        };

        var fetchedIds = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/child/comment", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/child/attachment", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [] }""");
            }

            foreach (var (id, json) in pages)
            {
                if (path.EndsWith($"/rest/api/content/{id}", StringComparison.OrdinalIgnoreCase))
                {
                    fetchedIds.Add(id);
                    return StubHttpMessageHandler.JsonResponse(json);
                }
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var client = CreateClient(handler);
        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-10",
                Summary = "Cykl",
                RemoteLinks =
                [
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/spaces/FIN/pages/100/Strona-L1",
                        Title = "Strona L1"
                    }
                ]
            }
        };

        var result = await client.FetchLinkedPagesAsync(issues);

        Assert.Equal(2, result.Pages.Count);
        Assert.DoesNotContain("300", fetchedIds);
        Assert.Equal(1, result.SkippedOutOfScopeLinks);

        var l2 = result.Pages.Single(p => p.PageId == "200");
        Assert.Equal(2, l2.Depth);
        Assert.Contains("[Link poza zakresem eksportu (poziom >2): Strona L3]", l2.MarkdownBody);
    }

    [Fact]
    public async Task FetchLinkedPagesAsync_EnforcesMaxL2PagesPerL1AndAllowedSpaces()
    {
        var l1Body = string.Join('\n',
        [
            $"<a href=\"{BaseUrl}/spaces/FIN/pages/201/L2-1\">L2-1</a>",
            $"<a href=\"{BaseUrl}/spaces/OTHER/pages/202/Blocked\">Blocked</a>",
            $"<a href=\"{BaseUrl}/spaces/FIN/pages/203/L2-2\">L2-2</a>",
            $"<a href=\"{BaseUrl}/spaces/FIN/pages/204/L2-3\">L2-3</a>"
        ]);

        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/child/comment", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/child/attachment", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [] }""");
            }

            if (path.EndsWith("/rest/api/content/100", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.JsonResponse(PageJson("100", "FIN", "Root L1", l1Body));
            if (path.EndsWith("/rest/api/content/201", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.JsonResponse(PageJson("201", "FIN", "L2-1", "<p>One</p>"));
            if (path.EndsWith("/rest/api/content/202", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.JsonResponse(PageJson("202", "OTHER", "Blocked", "<p>No</p>"));
            if (path.EndsWith("/rest/api/content/203", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.JsonResponse(PageJson("203", "FIN", "L2-2", "<p>Two</p>"));
            if (path.EndsWith("/rest/api/content/204", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.JsonResponse(PageJson("204", "FIN", "L2-3", "<p>Three</p>"));

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var client = CreateClient(handler, maxL2PerL1: 2, allowedSpaces: ["FIN"]);
        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-99",
                Summary = "Limity",
                RemoteLinks =
                [
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/spaces/FIN/pages/100/Root-L1",
                        Title = "Root L1"
                    }
                ]
            }
        };

        var result = await client.FetchLinkedPagesAsync(issues);

        Assert.Equal(3, result.Pages.Count); // L1 + 2 L2 pages
        Assert.Equal(["100", "201", "203"], result.Pages.Select(p => p.PageId).ToArray());
        Assert.Equal(1, result.SkippedDisallowedSpaceLinks);
        Assert.Equal(1, result.SkippedL2LimitLinks);
    }

    [Fact]
    public void ConfluenceHtmlConverter_RemovesTocAndConvertsCodeCalloutAndImages()
    {
        var converter = new ConfluenceHtmlConverter();
        const string xhtml = """
            <ac:structured-macro ac:name="toc">
              <ac:parameter ac:name="maxLevel">3</ac:parameter>
            </ac:structured-macro>
            <ac:structured-macro ac:name="children" />
            <h2>Architektura</h2>
            <p>Krotki opis systemu.</p>
            <ac:structured-macro ac:name="code">
              <ac:parameter ac:name="language">csharp</ac:parameter>
              <ac:plain-text-body><![CDATA[var x = 1;]]></ac:plain-text-body>
            </ac:structured-macro>
            <ac:structured-macro ac:name="info">
              <ac:rich-text-body><p>Wazna uwaga</p></ac:rich-text-body>
            </ac:structured-macro>
            <ac:image><ri:attachment ri:filename="diagram.png" /></ac:image>
            """;

        var converted = converter.ConvertToMarkdown(xhtml, BaseUrl);

        Assert.DoesNotContain("toc", converted.Markdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("children", converted.Markdown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Architektura", converted.Markdown);
        Assert.Contains("var x = 1;", converted.Markdown);
        Assert.Contains("> Wazna uwaga", converted.Markdown);
        Assert.Contains("images/diagram.png", converted.Markdown);
    }

    [Fact]
    public async Task FetchLinkedPagesAsync_Cloud_UsesApiV2ForPagesSpacesCommentsAndAttachments()
    {
        var spaceByIdLookups = new Dictionary<string, int>();

        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path.EndsWith("/api/v2/spaces/98305", StringComparison.OrdinalIgnoreCase))
            {
                spaceByIdLookups["98305"] = spaceByIdLookups.GetValueOrDefault("98305") + 1;
                return StubHttpMessageHandler.JsonResponse("""{ "id": "98305", "key": "FIN", "name": "Finanse" }""");
            }

            if (path.EndsWith("/api/v2/spaces/99999", StringComparison.OrdinalIgnoreCase))
            {
                spaceByIdLookups["99999"] = spaceByIdLookups.GetValueOrDefault("99999") + 1;
                return StubHttpMessageHandler.JsonResponse("""{ "id": "99999", "key": "OTHER", "name": "Inna" }""");
            }

            if (path.EndsWith("/api/v2/spaces", StringComparison.OrdinalIgnoreCase)
                && query.Contains("keys=FIN", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [ { "id": "98305", "key": "FIN" } ] }""");
            }

            if (path.EndsWith("/api/v2/pages/500", StringComparison.OrdinalIgnoreCase)
                && query.Contains("body-format=storage", StringComparison.OrdinalIgnoreCase))
            {
                const string xhtml = """<p>L1 v2</p><ac:link><ri:page ri:space-key="FIN" ri:content-title="Spec L2" /></ac:link>""";
                return StubHttpMessageHandler.JsonResponse(PageV2Json("500", "98305", "Root V2", xhtml));
            }

            if (path.EndsWith("/api/v2/pages/501", StringComparison.OrdinalIgnoreCase)
                && query.Contains("body-format=storage", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse(PageV2Json("501", "99999", "Blocked V2", "<p>Denied</p>"));
            }

            if (path.EndsWith("/api/v2/pages", StringComparison.OrdinalIgnoreCase)
                && query.Contains("space-id=98305", StringComparison.OrdinalIgnoreCase)
                && query.Contains("title=Spec", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse(
                    $$"""{ "results": [ {{PageV2Json("502", "98305", "Spec L2", "<p>Tresc L2 v2</p>")}} ] }""");
            }

            if (path.EndsWith("/api/v2/pages/500/footer-comments", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""
                    {
                      "results": [
                        {
                          "id": "c1",
                          "version": { "createdAt": "2026-01-16T08:00:00Z", "authorId": "user-123" },
                          "body": { "storage": { "value": "<p>Komentarz v2</p>" } }
                        }
                      ]
                    }
                    """);
            }

            if (path.EndsWith("/api/v2/pages/500/attachments", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""
                    {
                      "results": [
                        {
                          "id": "a1",
                          "title": "schema.png",
                          "mediaType": "image/png",
                          "fileSize": 4096,
                          "downloadLink": "/download/attachments/500/schema.png?version=1"
                        }
                      ]
                    }
                    """);
            }

            if (path.EndsWith("/footer-comments", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/attachments", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [] }""");
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var client = CreateClient(handler, authMode: AtlassianAuthMode.Cloud, allowedSpaces: ["FIN"]);
        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-200",
                Summary = "Cloud v2",
                RemoteLinks =
                [
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/pages/viewpage.action?pageId=500",
                        Title = "Root V2"
                    },
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/pages/viewpage.action?pageId=501",
                        Title = "Blocked V2"
                    }
                ]
            }
        };

        var result = await client.FetchLinkedPagesAsync(issues);

        Assert.Equal(2, result.Pages.Count);
        Assert.Equal(1, result.SkippedDisallowedSpaceLinks);
        Assert.Equal(1, spaceByIdLookups["98305"]); // Cached across L1/L2
        Assert.Equal(1, spaceByIdLookups["99999"]);

        var l1 = result.Pages.Single(p => p.PageId == "500");
        Assert.Equal("FIN", l1.SpaceKey);
        Assert.Equal(1, l1.Depth);
        Assert.Single(l1.Comments);
        Assert.Equal("Komentarz v2", l1.Comments[0].MarkdownBody);
        Assert.Single(l1.Attachments);
        Assert.Equal("image/png", l1.Attachments[0].MimeType);
        Assert.Equal(4096, l1.Attachments[0].SizeBytes);
        Assert.True(l1.Attachments[0].IsImage);
        Assert.Equal($"{BaseUrl}/download/attachments/500/schema.png?version=1", l1.Attachments[0].DownloadUrl);

        var l2 = result.Pages.Single(p => p.PageId == "502");
        Assert.Equal("FIN", l2.SpaceKey);
        Assert.Equal(2, l2.Depth);
        Assert.Contains("Tresc L2 v2", l2.MarkdownBody);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.Contains("/rest/api/content", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FetchLinkedPagesAsync_FallsBackFromV1ToV2On410Gone()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/rest/api/content/", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.Gone);
            }

            if (path.EndsWith("/api/v2/pages/100", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse(PageV2Json("100", "98305", "Fallback Page", "<p>OK v2</p>"));
            }

            if (path.EndsWith("/api/v2/spaces/98305", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "id": "98305", "key": "FIN" }""");
            }

            if (path.EndsWith("/api/v2/pages/100/footer-comments", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/api/v2/pages/100/attachments", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.JsonResponse("""{ "results": [] }""");
            }

            return StubHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var client = CreateClient(handler, authMode: AtlassianAuthMode.DataCenter);
        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-410",
                Summary = "Fallback test",
                RemoteLinks =
                [
                    new JiraRemoteLinkModel
                    {
                        Url = $"{BaseUrl}/spaces/FIN/pages/100/Fallback",
                        Title = "Fallback"
                    }
                ]
            }
        };

        var result = await client.FetchLinkedPagesAsync(issues);

        Assert.Single(result.Pages);
        Assert.Equal("100", result.Pages[0].PageId);
        Assert.Equal("FIN", result.Pages[0].SpaceKey);
        Assert.Contains("OK v2", result.Pages[0].MarkdownBody);
        Assert.Contains(handler.Requests, r => r.Uri.AbsolutePath.Contains("/rest/api/content/100", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.Requests, r => r.Uri.AbsolutePath.Contains("/api/v2/pages/100", StringComparison.OrdinalIgnoreCase));
    }

    private static ConfluenceClient CreateClient(
        HttpMessageHandler handler,
        int maxL2PerL1 = 5,
        List<string>? allowedSpaces = null,
        AtlassianAuthMode authMode = AtlassianAuthMode.DataCenter)
    {
        var confluenceOptions = new ConfluenceOptions
        {
            BaseUrl = BaseUrl,
            AuthMode = authMode,
            MaxL2PagesPerL1 = maxL2PerL1,
            AllowedSpaces = allowedSpaces ?? [],
            Email = authMode == AtlassianAuthMode.Cloud ? "bot@example.gov.pl" : null,
            ApiToken = authMode == AtlassianAuthMode.Cloud ? "dummy-token" : null,
            PersonalAccessToken = authMode == AtlassianAuthMode.DataCenter ? "pat-dummy-token" : null
        };

        return new ConfluenceClient(
            new HttpClient(handler),
            Options.Create(confluenceOptions),
            Options.Create(new JiraOptions()),
            Options.Create(new ExportOptions()),
            new ConfluenceHtmlConverter(),
            NullLogger<ConfluenceClient>.Instance);
    }

    private static string PageJson(string id, string spaceKey, string title, string storageXhtml)
    {
        var escapedXhtml = System.Text.Json.JsonEncodedText.Encode(storageXhtml).ToString();
        return $$"""
            {
              "id": "{{id}}",
              "title": "{{title}}",
              "space": { "key": "{{spaceKey}}" },
              "version": { "when": "2026-01-15T10:00:00Z", "by": { "displayName": "Jan Nowak" } },
              "body": { "storage": { "value": "{{escapedXhtml}}" } },
              "_links": { "webui": "/spaces/{{spaceKey}}/pages/{{id}}" }
            }
            """;
    }

    private static string PageV2Json(string id, string spaceId, string title, string storageXhtml)
    {
        var escapedXhtml = System.Text.Json.JsonEncodedText.Encode(storageXhtml).ToString();
        return $$"""
            {
              "id": "{{id}}",
              "title": "{{title}}",
              "spaceId": "{{spaceId}}",
              "authorId": "user-123",
              "createdAt": "2026-01-15T10:00:00Z",
              "version": { "createdAt": "2026-01-15T10:00:00Z", "authorId": "user-123" },
              "body": { "storage": { "representation": "storage", "value": "{{escapedXhtml}}" } },
              "_links": { "webui": "/pages/viewpage.action?pageId={{id}}" }
            }
            """;
    }
}
