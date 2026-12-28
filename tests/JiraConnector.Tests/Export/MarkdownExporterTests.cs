using JiraConnector.Cli.Atlassian;
using JiraConnector.Cli.Export;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Export;
using JiraConnector.Cli.Models.Jira;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.Export;

public sealed class MarkdownExporterTests : IDisposable
{
    private readonly string _tempRoot;

    public MarkdownExporterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "JiraConnector_ExportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExportAsync_CreatesExpectedDirectoryLayoutFrontmatterAndRelativeLinks()
    {
        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundle = CreateSampleBundle();
        var bundleDir = await exporter.ExportAsync(bundle);

        var expectedDateDir = Path.Combine(_tempRoot, "2026-04-15");
        Assert.Equal(expectedDateDir, bundleDir);

        // Core files & folders per docs/spec.md
        Assert.True(File.Exists(Path.Combine(bundleDir, "_redaction_report.md")));
        Assert.True(File.Exists(Path.Combine(bundleDir, "_quarantine_images", "Jira", "PROJ-123", "screen_REDACTED.png")));
        Assert.True(File.Exists(Path.Combine(bundleDir, "_quarantine_images", "Confluence", "1001_architektura", "diagram_REDACTED.png")));

        var readyRoot = Path.Combine(bundleDir, "ready_for_claude");
        Assert.True(File.Exists(Path.Combine(readyRoot, "_index.md")));

        var jiraTaskPath = Path.Combine(readyRoot, "Jira", "PROJ-123", "PROJ-123_task.md");
        var jiraCommentsPath = Path.Combine(readyRoot, "Jira", "PROJ-123", "PROJ-123_comments.md");
        Assert.True(File.Exists(jiraTaskPath));
        Assert.True(File.Exists(jiraCommentsPath));
        Assert.True(Directory.Exists(Path.Combine(readyRoot, "Jira", "PROJ-123", "images")));

        var confPagePath = Path.Combine(readyRoot, "Confluence", "1001_architektura", "CONF-1001_page.md");
        var confCommentsPath = Path.Combine(readyRoot, "Confluence", "1001_architektura", "CONF-1001_comments.md");
        Assert.True(File.Exists(confPagePath));
        Assert.True(File.Exists(confCommentsPath));
        Assert.True(Directory.Exists(Path.Combine(readyRoot, "Confluence", "1001_architektura", "images")));

        var confL2PagePath = Path.Combine(readyRoot, "Confluence", "1002_szczegoly", "CONF-1002_page.md");
        Assert.True(File.Exists(confL2PagePath));

        // Verify YAML frontmatter & relative links in Jira task
        var taskMd = await File.ReadAllTextAsync(jiraTaskPath);
        Assert.StartsWith("---", taskMd);
        Assert.Contains("type: jira_issue", taskMd);
        Assert.Contains("key: PROJ-123", taskMd);
        Assert.Contains("./PROJ-123_comments.md", taskMd);
        Assert.Contains("../../Confluence/1001_architektura/CONF-1001_page.md", taskMd);
        Assert.Contains("../../../_quarantine_images/Jira/PROJ-123/screen_REDACTED.png", taskMd);
        Assert.Contains("[Pominięto załącznik: umowa.pdf — sprawdź ręcznie]", taskMd);

        // Verify _index.md links
        var indexMd = await File.ReadAllTextAsync(Path.Combine(readyRoot, "_index.md"));
        Assert.StartsWith("---", indexMd);
        Assert.Contains("./Jira/PROJ-123/PROJ-123_task.md", indexMd);
        Assert.Contains("./Confluence/1001_architektura/CONF-1001_page.md", indexMd);
        Assert.Contains("./Confluence/1002_szczegoly/CONF-1002_page.md", indexMd);
        Assert.Contains("../_redaction_report.md", indexMd);
    }

    [Fact]
    public async Task ExportAsync_RedactionReportContainsOnlyAggregatedStatsAndZeroRawPii()
    {
        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundle = CreateSampleBundle();
        var bundleDir = await exporter.ExportAsync(bundle);
        var reportMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "_redaction_report.md"));

        Assert.Contains("Layer1Metadata", reportMd);
        Assert.Contains("Layer2Deterministic", reportMd);
        Assert.Contains("Layer3PresidioNlp", reportMd);
        Assert.Contains("Layer4ImageOcr", reportMd);
        Assert.Contains("PESEL", reportMd);
        Assert.Contains("PERSON", reportMd);
        Assert.Contains("PROJ-123", reportMd);

        // Raw PII must never appear in the report
        Assert.DoesNotContain("Jan Kowalski", reportMd);
        Assert.DoesNotContain("jan.kowalski@gov.pl", reportMd);
        Assert.DoesNotContain("44051401359", reportMd);
        Assert.DoesNotContain("5260250995", reportMd);
    }

    [Fact]
    public async Task ExportAsync_SanitizesPathTraversalSegments()
    {
        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundle = new ExportBundle
        {
            BundleDate = new DateOnly(2026, 4, 15),
            ExecutedJql = "project = SEC",
            JiraIssues =
            [
                new JiraIssueModel
                {
                    Key = "../../evil/PROJ-9",
                    Summary = "Security test",
                    Description = "Safe description"
                }
            ],
            RedactedImages =
            [
                new RedactedImageResult
                {
                    SourceCategory = "Jira",
                    SourceFolder = "../../evil/PROJ-9",
                    OriginalFileName = "../../../secret.png",
                    RedactedFileName = "../../../secret_REDACTED.png",
                    RedactedBytes = [1, 2, 3]
                }
            ]
        };

        var bundleDir = await exporter.ExportAsync(bundle);
        var fullTempRoot = Path.GetFullPath(_tempRoot);

        // Every created file must remain strictly inside _tempRoot
        foreach (var file in Directory.EnumerateFiles(bundleDir, "*", SearchOption.AllDirectories))
        {
            Assert.StartsWith(fullTempRoot + Path.DirectorySeparatorChar, Path.GetFullPath(file));
        }

        Assert.False(File.Exists(Path.Combine(_tempRoot, "secret_REDACTED.png")));
    }

    [Fact]
    public async Task QuarantineService_ApproveMovesRedactedImageAndUpdatesMarkdownReference()
    {
        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundle = CreateSampleBundle();
        var bundleDir = await exporter.ExportAsync(bundle);

        var pendingBefore = quarantine.ListPendingImages(bundleDir);
        Assert.Equal(2, pendingBefore.Count);

        var approved = await quarantine.ApproveImagesAsync(bundleDir, approveAll: false, specificRelativeFile: "Jira/PROJ-123");
        Assert.Single(approved);

        var approvedPath = Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-123", "images", "screen_REDACTED.png");
        var oldQuarantinePath = Path.Combine(bundleDir, "_quarantine_images", "Jira", "PROJ-123", "screen_REDACTED.png");

        Assert.True(File.Exists(approvedPath));
        Assert.False(File.Exists(oldQuarantinePath));

        var taskMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-123", "PROJ-123_task.md"));
        Assert.Contains("images/screen_REDACTED.png", taskMd);
        Assert.DoesNotContain("../../../_quarantine_images/Jira/PROJ-123/screen_REDACTED.png", taskMd);

        var pendingAfter = quarantine.ListPendingImages(bundleDir);
        Assert.Single(pendingAfter);
    }

    [Fact]
    public async Task QuarantineService_ApproveRejectsPathTraversalSelector()
    {
        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundleDir = await exporter.ExportAsync(CreateSampleBundle());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            quarantine.ApproveImagesAsync(bundleDir, approveAll: false, specificRelativeFile: "../../etc/passwd"));
    }

    [Fact]
    public async Task PublishService_DryRunAndPublishAndArchiveWorkAsExpected()
    {
        var bundleDir = Path.Combine(_tempRoot, "2026-04-15");
        var taskDir = Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-42");
        Directory.CreateDirectory(taskDir);

        var taskFile = Path.Combine(taskDir, "PROJ-42_task.md");
        await File.WriteAllTextAsync(taskFile, """
            ---
            type: jira_issue
            key: PROJ-42
            ---

            # Refined feature

            Implement **safe** validation.
            """);

        var stubJira = new StubJiraClient();
        var service = new PublishService(
            new PlaceholderScanner(),
            new WikiMarkupConverter(),
            stubJira,
            NullLogger<PublishService>.Instance);

        // Dry run: no API calls, no archive
        var dryRunResults = await service.PublishAsync(taskFile, bundleDir, dryRun: true);
        Assert.Single(dryRunResults);
        Assert.True(dryRunResults[0].Succeeded);
        Assert.True(dryRunResults[0].IsDryRun);
        Assert.Contains("h1. Refined feature", dryRunResults[0].ConvertedWikiMarkup);
        Assert.Contains("*safe*", dryRunResults[0].ConvertedWikiMarkup);
        Assert.Empty(stubJira.UpdatedDescriptions);
        Assert.Empty(stubJira.AddedComments);
        Assert.False(Directory.Exists(Path.Combine(bundleDir, "published")));

        // Real publish (description): calls Jira API and archives
        var publishResults = await service.PublishAsync(taskFile, bundleDir, dryRun: false, asComment: false);
        Assert.Single(publishResults);
        Assert.True(publishResults[0].Succeeded);
        Assert.Single(stubJira.UpdatedDescriptions);
        Assert.Equal("PROJ-42", stubJira.UpdatedDescriptions[0].Key);
        Assert.NotNull(publishResults[0].ArchivedPath);
        Assert.True(File.Exists(publishResults[0].ArchivedPath));
    }

    [Fact]
    public async Task PublishService_BlocksPublishingWhenPlaceholdersRemain()
    {
        var bundleDir = Path.Combine(_tempRoot, "2026-04-15");
        var taskDir = Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-77");
        Directory.CreateDirectory(taskDir);

        var taskFile = Path.Combine(taskDir, "PROJ-77_task.md");
        await File.WriteAllTextAsync(taskFile, """
            ---
            type: jira_issue
            key: PROJ-77
            ---

            Kontakt do [Użytkownik_1] przez [EMAIL].
            """);

        var stubJira = new StubJiraClient();
        var service = new PublishService(
            new PlaceholderScanner(),
            new WikiMarkupConverter(),
            stubJira,
            NullLogger<PublishService>.Instance);

        var results = await service.PublishAsync(taskFile, bundleDir, dryRun: false);
        Assert.Single(results);
        Assert.False(results[0].Succeeded);
        Assert.Equal(2, results[0].Violations.Count);
        Assert.All(results[0].Violations, v => Assert.Equal(6, v.LineNumber));
        Assert.Empty(stubJira.UpdatedDescriptions);
        Assert.Empty(stubJira.AddedComments);
    }

    [Fact]
    public async Task PublishService_IgnoresFrontmatterPlaceholdersButBlocksBodyWithAccurateLineNumber()
    {
        var bundleDir = Path.Combine(_tempRoot, "2026-04-15");
        var taskDir = Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-88");
        Directory.CreateDirectory(taskDir);

        var cleanTaskFile = Path.Combine(taskDir, "PROJ-88_clean_task.md");
        await File.WriteAllTextAsync(cleanTaskFile, """
            ---
            type: jira_issue
            key: PROJ-88
            reporter: '[Użytkownik_1]'
            ---

            Czysty opis bez placeholderów.
            """);

        var dirtyTaskFile = Path.Combine(taskDir, "PROJ-88_dirty_task.md");
        await File.WriteAllTextAsync(dirtyTaskFile, """
            ---
            type: jira_issue
            key: PROJ-88
            reporter: '[Użytkownik_1]'
            ---

            Pierwsza linia treści.
            Kontakt: [EMAIL]
            """);

        var stubJira = new StubJiraClient();
        var service = new PublishService(
            new PlaceholderScanner(),
            new WikiMarkupConverter(),
            stubJira,
            NullLogger<PublishService>.Instance);

        // Clean body with reporter placeholder in frontmatter should pass
        var cleanResults = await service.PublishAsync(cleanTaskFile, bundleDir, dryRun: true);
        Assert.Single(cleanResults);
        Assert.True(cleanResults[0].Succeeded);
        Assert.Empty(cleanResults[0].Violations);

        // Placeholder in body should block with exact source file line number (line 8)
        var dirtyResults = await service.PublishAsync(dirtyTaskFile, bundleDir, dryRun: false);
        Assert.Single(dirtyResults);
        Assert.False(dirtyResults[0].Succeeded);
        var violation = Assert.Single(dirtyResults[0].Violations);
        Assert.Equal("[EMAIL]", violation.PlaceholderToken);
        Assert.Equal(8, violation.LineNumber);
        Assert.Empty(stubJira.UpdatedDescriptions);
    }

    [Fact]
    public async Task ExportAsync_QuarantinesOfficeAndCsvAttachmentsAndMarksManualAnonymization()
    {
        Assert.True(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("raport.xlsx"));
        Assert.True(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("stary.xls"));
        Assert.True(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("opis.docx"));
        Assert.True(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("notatka.doc"));
        Assert.True(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("dane.csv"));
        Assert.False(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("umowa.pdf"));
        Assert.False(QuarantinedAttachmentResult.IsDownloadableOfficeOrCsv("screen.png"));

        var quarantine = new QuarantineService(NullLogger<QuarantineService>.Instance);
        var options = Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot });
        var exporter = new MarkdownExporter(quarantine, options, NullLogger<MarkdownExporter>.Instance);

        var bundle = new ExportBundle
        {
            BundleDate = new DateOnly(2026, 4, 15),
            ExecutedJql = "project = PROJ",
            JiraIssues =
            [
                new JiraIssueModel
                {
                    Key = "PROJ-123",
                    Summary = "Załączniki biurowe",
                    Description = "Opis",
                    Attachments =
                    [
                        new JiraAttachmentModel { FileName = "raport.xlsx", SizeBytes = 128 },
                        new JiraAttachmentModel { FileName = "czysty.csv", SizeBytes = 64 },
                        new JiraAttachmentModel { FileName = "stary.xls", SizeBytes = 64 },
                        new JiraAttachmentModel { FileName = "umowa.pdf", SizeBytes = 256 }
                    ]
                }
            ],
            QuarantinedAttachments =
            [
                new QuarantinedAttachmentResult
                {
                    SourceType = "Jira",
                    SourceId = "PROJ-123",
                    FileName = "raport.xlsx",
                    Bytes = [1, 2, 3, 4],
                    WasScanned = true,
                    DetectedPiiCount = 2,
                    DetectedCategories = ["PESEL", "PERSON"]
                },
                new QuarantinedAttachmentResult
                {
                    SourceType = "Jira",
                    SourceId = "PROJ-123",
                    FileName = "czysty.csv",
                    Bytes = [5, 6, 7],
                    WasScanned = true,
                    DetectedPiiCount = 0
                },
                new QuarantinedAttachmentResult
                {
                    SourceType = "Jira",
                    SourceId = "PROJ-123",
                    FileName = "stary.xls",
                    Bytes = [8, 9],
                    WasScanned = false,
                    ScanNote = "Format binarny lub uszkodzony — sprawdź ręcznie"
                }
            ]
        };

        var bundleDir = await exporter.ExportAsync(bundle);
        var quarantinedPath = Path.Combine(bundleDir, "_quarantine_attachments", "Jira", "PROJ-123", "raport.xlsx");
        Assert.True(File.Exists(quarantinedPath));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(bundleDir, "ready_for_claude"), "*.xlsx", SearchOption.AllDirectories));

        var taskMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "ready_for_claude", "Jira", "PROJ-123", "PROJ-123_task.md"));
        Assert.Contains("../../../_quarantine_attachments/Jira/PROJ-123/raport.xlsx", taskMd);
        Assert.Contains("sugestia: w pliku `raport.xlsx` występują dane do zanonimizowania (2: PESEL, PERSON)", taskMd);
        Assert.Contains("zeskanowano, nie wykryto danych do zanonimizowania", taskMd);
        Assert.Contains("nie przeskanowano (Format binarny lub uszkodzony — sprawdź ręcznie) — sprawdź ręcznie", taskMd);
        Assert.Contains("[Pominięto załącznik: umowa.pdf — sprawdź ręcznie]", taskMd);

        var indexMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "ready_for_claude", "_index.md"));
        Assert.Contains("## Załączniki biurowe / CSV (skan PII — bez modyfikacji pliku)", indexMd);
        Assert.Contains("raport.xlsx", indexMd);
        Assert.Contains("2: PESEL, PERSON", indexMd);

        var reportMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "_redaction_report.md"));
        Assert.Contains("## Załączniki biurowe / CSV (skan PII — bez modyfikacji pliku)", reportMd);
        Assert.Contains("raport.xlsx", reportMd);
        Assert.Contains("2: PESEL, PERSON", reportMd);
    }

    private static ExportBundle CreateSampleBundle()
    {
        var summary = new RedactionSummary
        {
            PseudonymizedUsersCount = 2,
            RedactedImagesCount = 2,
            SkippedNonImageAttachmentsCount = 1
        };
        summary.Records.Add(new RedactionRecord(RedactionLayer.Layer1Metadata, "USER", "PROJ-123", "Reporter"));
        summary.Records.Add(new RedactionRecord(RedactionLayer.Layer2Deterministic, "PESEL", "PROJ-123", "Description"));
        summary.Records.Add(new RedactionRecord(RedactionLayer.Layer3PresidioNlp, "PERSON", "CONF-1001", "MarkdownBody", 0.91));
        summary.Records.Add(new RedactionRecord(RedactionLayer.Layer4ImageOcr, "IMAGE_OCR", "PROJ-123", "Attachment"));

        return new ExportBundle
        {
            BundleDate = new DateOnly(2026, 4, 15),
            ExecutedJql = "status IN (\"ToRefinement\", \"ToDo\")",
            JiraIssues =
            [
                new JiraIssueModel
                {
                    Key = "PROJ-123",
                    Summary = "Walidacja wniosku",
                    Description = "Opis bez surowych danych.",
                    AcceptanceCriteria = "1. Zwraca HTTP 200.",
                    Status = "ToRefinement",
                    IssueType = "Story",
                    Priority = "High",
                    Reporter = "[Użytkownik_1]",
                    Created = new DateTimeOffset(2026, 4, 10, 9, 0, 0, TimeSpan.Zero),
                    Comments =
                    [
                        new JiraCommentModel
                        {
                            Id = "c1",
                            Author = "[Użytkownik_2]",
                            Body = "Potwierdzono zakres.",
                            Created = new DateTimeOffset(2026, 4, 11, 10, 30, 0, TimeSpan.Zero)
                        }
                    ],
                    Attachments =
                    [
                        new JiraAttachmentModel { FileName = "screen.png", IsImage = true, SizeBytes = 1024 },
                        new JiraAttachmentModel { FileName = "umowa.pdf", IsImage = false, SizeBytes = 2048 }
                    ]
                }
            ],
            Confluence = new ConfluenceFetchResult
            {
                DeduplicatedHits = 1,
                Pages =
                [
                    new ConfluencePageModel
                    {
                        PageId = "1001",
                        SpaceKey = "ARCH",
                        Title = "Architektura",
                        Slug = "architektura",
                        Depth = 1,
                        Author = "[Użytkownik_1]",
                        MarkdownBody = "Treść strony L1.",
                        LinkedFromJiraKeys = ["PROJ-123"],
                        LinkedPageIds = ["1002"],
                        Attachments =
                        [
                            new ConfluenceAttachmentModel { FileName = "diagram.png", IsImage = true, SizeBytes = 512 }
                        ]
                    },
                    new ConfluencePageModel
                    {
                        PageId = "1002",
                        SpaceKey = "ARCH",
                        Title = "Szczegóły",
                        Slug = "szczegoly",
                        Depth = 2,
                        Author = "[Użytkownik_2]",
                        MarkdownBody = "Treść strony L2."
                    }
                ]
            },
            RedactedImages =
            [
                new RedactedImageResult
                {
                    SourceCategory = "Jira",
                    SourceFolder = "PROJ-123",
                    OriginalFileName = "screen.png",
                    RedactedFileName = "screen_REDACTED.png",
                    RedactedBytes = [137, 80, 78, 71]
                },
                new RedactedImageResult
                {
                    SourceCategory = "Confluence",
                    SourceFolder = "1001_architektura",
                    OriginalFileName = "diagram.png",
                    RedactedFileName = "diagram_REDACTED.png",
                    RedactedBytes = [137, 80, 78, 71]
                }
            ],
            RedactionSummary = summary
        };
    }

    private sealed class StubJiraClient : IJiraClient
    {
        public List<(string Key, string WikiMarkup)> UpdatedDescriptions { get; } = [];
        public List<(string Key, string WikiMarkup)> AddedComments { get; } = [];

        public Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(string? jqlOverride = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JiraIssueModel>>([]);

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string contentUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(Array.Empty<byte>());

        public Task UpdateIssueDescriptionAsync(string issueKey, string jiraWikiMarkup, CancellationToken cancellationToken = default)
        {
            UpdatedDescriptions.Add((issueKey, jiraWikiMarkup));
            return Task.CompletedTask;
        }

        public Task AddCommentAsync(string issueKey, string jiraWikiMarkup, CancellationToken cancellationToken = default)
        {
            AddedComments.Add((issueKey, jiraWikiMarkup));
            return Task.CompletedTask;
        }
    }
}
