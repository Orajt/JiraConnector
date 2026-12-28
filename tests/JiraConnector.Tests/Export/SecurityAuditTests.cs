using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JiraConnector.Cli.Atlassian;
using JiraConnector.Cli.Export;
using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Jira;
using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using YamlDotNet.Serialization;

namespace JiraConnector.Tests.Export;

/// <summary>
/// Automated security, license, RODO compliance, and hardening audit tests
/// verifying all hard engineering rules from docs/spec.md, docs/PLAN.md, and docs/AGENTS.md.
/// </summary>
public sealed class SecurityAuditTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly HashSet<string> AllowedLicenseExpressions = new(StringComparer.OrdinalIgnoreCase)
    {
        "MIT",
        "Apache-2.0",
        "BSD-3-Clause"
    };

    private readonly string _tempRoot;

    public SecurityAuditTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "JiraConnector_SecurityAudit_" + Guid.NewGuid().ToString("N"));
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
    public void AppsettingsJson_ContainsNoHardcodedSecretsAndUsesLoopbackPresidioUrls()
    {
        var path = Path.Combine(RepoRoot, "src", "JiraConnector.Cli", "appsettings.json");
        Assert.True(File.Exists(path), $"Missing {path}");

        var rawJson = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        // No credentials or base URLs committed in Jira or Confluence sections.
        foreach (var sectionName in new[] { "Jira", "Confluence" })
        {
            var section = root.GetProperty(sectionName);
            Assert.True(string.IsNullOrWhiteSpace(section.GetProperty("BaseUrl").GetString()));
            Assert.False(section.TryGetProperty("Email", out var email) && !string.IsNullOrWhiteSpace(email.GetString()));
            Assert.False(section.TryGetProperty("ApiToken", out var token) && !string.IsNullOrWhiteSpace(token.GetString()));
            Assert.False(section.TryGetProperty("PersonalAccessToken", out var pat) && !string.IsNullOrWhiteSpace(pat.GetString()));
            Assert.False(section.TryGetProperty("Password", out var pwd) && !string.IsNullOrWhiteSpace(pwd.GetString()));
        }

        // Presidio endpoints must strictly target loopback.
        var presidio = root.GetProperty("Presidio");
        var analyzerUri = PresidioClient.ValidateLoopbackUri(
            presidio.GetProperty("AnalyzerBaseUrl").GetString()!,
            "AnalyzerBaseUrl");
        var redactorUri = PresidioClient.ValidateLoopbackUri(
            presidio.GetProperty("ImageRedactorBaseUrl").GetString()!,
            "ImageRedactorBaseUrl");

        Assert.Equal("127.0.0.1", analyzerUri.Host);
        Assert.Equal("127.0.0.1", redactorUri.Host);
        Assert.DoesNotContain("@", rawJson, StringComparison.Ordinal);
    }

    [Fact]
    public void CliCsproj_ConfiguresUserSecretsId()
    {
        var csprojPath = Path.Combine(RepoRoot, "src", "JiraConnector.Cli", "JiraConnector.Cli.csproj");
        var doc = XDocument.Load(csprojPath);
        var userSecretsId = doc.Descendants("UserSecretsId").Select(e => e.Value.Trim()).FirstOrDefault();

        Assert.False(string.IsNullOrWhiteSpace(userSecretsId));
        Assert.True(Guid.TryParse(userSecretsId, out _), $"Expected GUID UserSecretsId, got '{userSecretsId}'.");
    }

    [Fact]
    public void GitIgnore_ExcludesSecretsAndExportDirectories()
    {
        var gitIgnorePath = Path.Combine(RepoRoot, ".gitignore");
        var lines = File.ReadAllLines(gitIgnorePath)
            .Select(l => l.Trim())
            .ToHashSet(StringComparer.Ordinal);

        string[] requiredEntries =
        [
            "output/",
            "_quarantine_images/",
            "ready_for_claude/",
            "published/",
            "appsettings.Development.json",
            "appsettings.Local.json",
            "secrets.json",
            ".env"
        ];

        foreach (var entry in requiredEntries)
        {
            Assert.Contains(entry, lines);
        }
    }

    [Fact]
    public void DockerCompose_BindsAllPortsStrictlyToLoopback()
    {
        var composePath = Path.Combine(RepoRoot, "docker", "docker-compose.yml");
        Assert.True(File.Exists(composePath));

        var deserializer = new DeserializerBuilder().Build();
        var root = deserializer.Deserialize<Dictionary<object, object>>(File.ReadAllText(composePath));
        var services = Assert.IsAssignableFrom<Dictionary<object, object>>(root["services"]);
        Assert.NotEmpty(services);

        var totalPortMappings = 0;
        foreach (var (serviceNameObj, serviceDefObj) in services)
        {
            var serviceName = serviceNameObj.ToString()!;
            var serviceDef = Assert.IsAssignableFrom<Dictionary<object, object>>(serviceDefObj);
            if (!serviceDef.TryGetValue("ports", out var portsObj))
            {
                continue;
            }

            var ports = Assert.IsAssignableFrom<List<object>>(portsObj);
            foreach (var portObj in ports)
            {
                var mapping = portObj.ToString()!;
                totalPortMappings++;
                Assert.True(
                    mapping.StartsWith("127.0.0.1:", StringComparison.Ordinal),
                    $"Service '{serviceName}' port mapping '{mapping}' must bind strictly to 127.0.0.1.");
            }
        }

        Assert.True(totalPortMappings >= 2, "Expected port mappings for presidio-analyzer and presidio-image-redactor.");
    }

    [Fact]
    public void DockerFiles_ContainNoSecretsNoGplAndDocumentCcBySaException()
    {
        string[] dockerFiles =
        [
            Path.Combine(RepoRoot, "docker", "docker-compose.yml"),
            Path.Combine(RepoRoot, "docker", "analyzer", "Dockerfile"),
            Path.Combine(RepoRoot, "docker", "analyzer", "nlp-pl.yaml"),
            Path.Combine(RepoRoot, "docker", "analyzer", "analyzer-pl.yaml"),
            Path.Combine(RepoRoot, "docker", "analyzer", "recognizers-pl.yaml"),
            Path.Combine(RepoRoot, "docker", "image-redactor", "Dockerfile"),
            Path.Combine(RepoRoot, "docker", "image-redactor", "requirements.txt"),
            Path.Combine(RepoRoot, "docker", "image-redactor", "app.py")
        ];

        var secretRegex = new Regex(
            @"(?i)(api[_-]?token|password|passwd|personal[_-]?access[_-]?token|ghp_|glpat-|sk-|xoxb-|AKIA)",
            RegexOptions.CultureInvariant);

        foreach (var file in dockerFiles)
        {
            var content = File.ReadAllText(file);
            Assert.False(secretRegex.IsMatch(content), $"Potential secret pattern detected in {file}.");
            Assert.DoesNotContain("gpl", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pymupdf", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fitz", content, StringComparison.OrdinalIgnoreCase);
        }

        var analyzerDockerfile = File.ReadAllText(Path.Combine(RepoRoot, "docker", "analyzer", "Dockerfile"));
        var redactorDockerfile = File.ReadAllText(Path.Combine(RepoRoot, "docker", "image-redactor", "Dockerfile"));
        Assert.Contains("CC BY-SA 4.0", analyzerDockerfile, StringComparison.Ordinal);
        Assert.Contains("pl_core_news_lg", analyzerDockerfile, StringComparison.Ordinal);
        Assert.Contains("tesseract-ocr-pol", redactorDockerfile, StringComparison.Ordinal);
        Assert.Contains("tesseract-ocr-eng", redactorDockerfile, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5002")]
    [InlineData("http://169.254.169.254:5002")]
    [InlineData("http://192.168.0.10:5002")]
    [InlineData("http://10.0.0.1:5002")]
    [InlineData("http://127.0.0.1.evil.example:5002")]
    [InlineData("https://presidio.example.com")]
    [InlineData("ftp://127.0.0.1:5002")]
    [InlineData("file:///etc/passwd")]
    public void PresidioClient_RejectsNonLoopbackAndUnsafeUrls(string unsafeUrl)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PresidioClient.ValidateLoopbackUri(unsafeUrl, "TestOption"));
    }

    [Fact]
    public void NuGetDependencies_DirectAndTransitive_HaveZeroCopyleftLicenses()
    {
        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(nugetRoot))
        {
            nugetRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget",
                "packages");
        }

        string[] assetsFiles =
        [
            Path.Combine(RepoRoot, "src", "JiraConnector.Cli", "obj", "project.assets.json"),
            Path.Combine(RepoRoot, "tests", "JiraConnector.Tests", "obj", "project.assets.json")
        ];

        var checkedPackages = 0;
        foreach (var assetsFile in assetsFiles)
        {
            Assert.True(File.Exists(assetsFile), $"Expected restored assets file at {assetsFile}.");
            using var doc = JsonDocument.Parse(File.ReadAllText(assetsFile));
            var libraries = doc.RootElement.GetProperty("libraries");

            foreach (var library in libraries.EnumerateObject())
            {
                if (!string.Equals(library.Value.GetProperty("type").GetString(), "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = library.Name.Split('/', 2);
                var packageId = parts[0];
                var version = parts[1];
                var nuspecPath = Path.Combine(
                    nugetRoot,
                    packageId.ToLowerInvariant(),
                    version.ToLowerInvariant(),
                    $"{packageId.ToLowerInvariant()}.nuspec");

                Assert.True(File.Exists(nuspecPath), $"Missing .nuspec for {packageId}/{version} at {nuspecPath}.");
                var nuspec = XDocument.Load(nuspecPath);
                var ns = nuspec.Root?.Name.Namespace ?? XNamespace.None;
                var metadata = nuspec.Root!.Element(ns + "metadata");
                Assert.NotNull(metadata);

                var licenseEl = metadata!.Element(ns + "license");
                var licenseUrlEl = metadata.Element(ns + "licenseUrl");
                if (licenseEl is not null && string.Equals(licenseEl.Attribute("type")?.Value, "expression", StringComparison.OrdinalIgnoreCase))
                {
                    var expr = licenseEl.Value.Trim();
                    Assert.DoesNotContain("GPL", expr, StringComparison.OrdinalIgnoreCase);
                    Assert.True(
                        AllowedLicenseExpressions.Contains(expr),
                        $"Disallowed license '{expr}' found on package {packageId}/{version}.");
                }
                else if (string.Equals(packageId, "xunit.abstractions", StringComparison.OrdinalIgnoreCase)
                         && licenseUrlEl?.Value.Contains("xunit/xunit/master/license.txt", StringComparison.OrdinalIgnoreCase) == true)
                {
                    // Legacy nuspec format used by xunit.abstractions 2.0.3 (Apache-2.0).
                }
                else
                {
                    Assert.Fail($"Package {packageId}/{version} lacks an allowed SPDX license expression (licenseUrl='{licenseUrlEl?.Value}').");
                }

                checkedPackages++;
            }
        }

        Assert.True(checkedPackages > 0);
    }

    [Fact]
    public void RedactionModels_ContainStrictlyMetadataAndNoRawPiiFields()
    {
        var recordProps = typeof(RedactionRecord)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["EntityType", "FieldName", "Layer", "Score", "SourceId"],
            recordProps);

        var summaryProps = typeof(RedactionSummary)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToArray();

        foreach (var forbidden in new[] { "RawValue", "OriginalText", "MatchedText", "Snippet", "UserMap" })
        {
            Assert.DoesNotContain(forbidden, summaryProps, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProductionSource_EnforcesRamOnlyImagesAndZeroPersistedUserMaps()
    {
        string[] ramOnlyDirectories =
        [
            Path.Combine(RepoRoot, "src", "JiraConnector.Cli", "Atlassian"),
            Path.Combine(RepoRoot, "src", "JiraConnector.Cli", "PiiEngine")
        ];

        var diskWriteRegex = new Regex(
            @"\b(File\.WriteAllBytes|File\.WriteAllText|File\.WriteAllLines|File\.AppendAllText|File\.Create|new\s+FileStream|new\s+StreamWriter)\b",
            RegexOptions.CultureInvariant);

        foreach (var dir in ramOnlyDirectories)
        {
            foreach (var csFile in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var source = File.ReadAllText(csFile);
                Assert.False(
                    diskWriteRegex.IsMatch(source),
                    $"Unexpected disk write API detected in RAM-only layer file: {csFile}.");
            }
        }
    }

    [Fact]
    public async Task HostileAllowlist_AndRepoAllowlist_NeverSuppressLayer2DeterministicRules()
    {
        const string pesel = "44051401359";
        const string nip = "526-025-02-74";
        const string regon9 = "123456785";
        const string regon14 = "12345678512347";
        const string iban = "PL61 1090 1014 0000 0712 1981 2874";
        const string idCard = "ABS123456";
        const string phone = "+48 501 234 567";
        const string email = "jan.kowalski@example.gov.pl";

        var repoAllowlistPath = Path.Combine(RepoRoot, "allowlist.yaml");
        var loader = new AllowlistLoader(NullLogger<AllowlistLoader>.Instance);
        var repoAllowlist = loader.LoadFromFile(repoAllowlistPath);

        // Ensure repository allowlist itself does not whitelist sample PII.
        foreach (var pii in new[] { pesel, nip, regon9, regon14, iban, idCard, phone, email })
        {
            Assert.False(repoAllowlist.IsAllowed(pii), $"allowlist.yaml unexpectedly allowed PII '{pii}'.");
        }

        // Now try a hostile allowlist attempting to bypass every Layer 2 rule.
        var hostileAllowlist = AllowlistLoader.Compile(new AllowlistConfig
        {
            Exact = [pesel, nip, regon9, regon14, iban, idCard, phone, email],
            Regex = [".*", @"\d+", @".+@.+"]
        });

        var pipeline = new AnonymizerPipeline(
            new FakePresidioClient(_ => []),
            new DeterministicRedactor(),
            hostileAllowlist,
            new FakeJiraClient([]),
            new FakeConfluenceClient([]),
            Options.Create(new PresidioOptions { ScoreThreshold = 0.65 }),
            Options.Create(new ExportOptions()),
            NullLogger<AnonymizerPipeline>.Instance);

        var summary = new RedactionSummary();
        var input = $"P:{pesel} N:{nip} R9:{regon9} R14:{regon14} I:{iban} D:{idCard} T:{phone} E:{email}";
        var output = await pipeline.AnonymizeTextAsync(input, "AUDIT-1", "Description", summary);

        Assert.Equal("P:[PESEL] N:[NIP] R9:[REGON] R14:[REGON] I:[IBAN] D:[DOWOD_OSOBISTY] T:[TELEFON] E:[EMAIL]", output);
        Assert.Equal(8, summary.CountsByLayer[RedactionLayer.Layer2Deterministic]);
    }

    [Fact]
    public async Task EndToEnd_ZeroRawPiiInReportAndLogs_AndZeroRawImagesOnDisk()
    {
        const string rawUser1 = "Jan Kowalski";
        const string rawUser2 = "Anna Nowak";
        const string rawPesel = "44051401359";
        const string rawNip = "5260250274";
        const string rawRegon = "123456785";
        const string rawIban = "PL61 1090 1014 0000 0712 1981 2874";
        const string rawIdCard = "ABS123456";
        const string rawPhone = "+48 501 234 567";
        const string rawEmail = "anna.nowak@example.gov.pl";
        const string rawCity = "Krakowie";
        var rawImageMarker = "RAW_UNREDACTED_IMAGE_SECRET_BYTES_12345"u8.ToArray();
        var redactedImageMarker = "REDACTED_OCR_IMAGE_SAFE_BYTES_99999"u8.ToArray();

        var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(loggerProvider);
        });

        var jiraClient = new FakeJiraClient(rawImageMarker);
        var confluenceClient = new FakeConfluenceClient(rawImageMarker);
        var presidioClient = new FakePresidioClient(
            analyzer: text =>
            {
                var hits = new List<PresidioEntityMatch>();
                var personIdx = text.IndexOf(rawUser1, StringComparison.Ordinal);
                if (personIdx >= 0)
                {
                    hits.Add(new PresidioEntityMatch("PERSON", personIdx, personIdx + rawUser1.Length, 0.94));
                }

                var locIdx = text.IndexOf(rawCity, StringComparison.Ordinal);
                if (locIdx >= 0)
                {
                    hits.Add(new PresidioEntityMatch("LOCATION", locIdx, locIdx + rawCity.Length, 0.87));
                }

                return hits;
            },
            ocrExtractor: (_, _) => new OcrExtractResult(
                $"PESEL {rawPesel}",
                [
                    new OcrWordBox("PESEL", 0, 5, 10, 10, 40, 20, 95.0),
                    new OcrWordBox(rawPesel, 6, 6 + rawPesel.Length, 55, 10, 90, 20, 95.0)
                ],
                800,
                200),
            applyBoxes: (_, _, _, _) => redactedImageMarker);

        var pipeline = new AnonymizerPipeline(
            presidioClient,
            new DeterministicRedactor(),
            new AllowlistLoader(loggerFactory.CreateLogger<AllowlistLoader>()),
            jiraClient,
            confluenceClient,
            Options.Create(new PresidioOptions
            {
                AllowlistPath = Path.Combine(RepoRoot, "allowlist.yaml"),
                ScoreThreshold = 0.65
            }),
            Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot }),
            loggerFactory.CreateLogger<AnonymizerPipeline>());

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "RODO-1",
                Summary = $"Wniosek dla {rawUser1}",
                Description = $"PESEL {rawPesel}, NIP {rawNip}, REGON {rawRegon}, IBAN {rawIban}, dowód {rawIdCard}, tel {rawPhone}, e-mail {rawEmail}, oddział w {rawCity}.",
                Reporter = rawUser1,
                Comments =
                [
                    new JiraCommentModel { Id = "c1", Author = rawUser2, Body = $"Sprawdzono dla {rawEmail}." }
                ],
                Attachments =
                [
                    new JiraAttachmentModel { Id = "img1", FileName = "dowod_skan.png", ContentUrl = "https://jira.local/img1", SizeBytes = rawImageMarker.Length, IsImage = true },
                    new JiraAttachmentModel { Id = "pdf1", FileName = "tajna_umowa.pdf", ContentUrl = "https://jira.local/pdf1", SizeBytes = 4096, IsImage = false }
                ]
            }
        };

        var confluence = new ConfluenceFetchResult
        {
            Pages =
            [
                new ConfluencePageModel
                {
                    PageId = "42",
                    SpaceKey = "FIN",
                    Title = "Procedura",
                    Slug = "procedura",
                    Depth = 1,
                    Author = rawUser2,
                    MarkdownBody = $"Kontakt: {rawPhone}, lokalizacja w {rawCity}.",
                    LinkedFromJiraKeys = ["RODO-1"],
                    Attachments =
                    [
                        new ConfluenceAttachmentModel { Id = "cimg1", FileName = "ekran.png", DownloadUrl = "https://confluence.local/cimg1", SizeBytes = rawImageMarker.Length, IsImage = true }
                    ]
                }
            ]
        };

        var bundle = await pipeline.SanitizeBundleAsync(
            issues,
            confluence,
            "status IN (\"ToRefinement\", \"ToDo\")",
            new DateOnly(2026, 12, 27));

        var quarantine = new QuarantineService(loggerFactory.CreateLogger<QuarantineService>());
        var exporter = new MarkdownExporter(
            quarantine,
            Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot }),
            loggerFactory.CreateLogger<MarkdownExporter>());

        var bundleDir = await exporter.ExportAsync(bundle);
        var reportContent = await File.ReadAllTextAsync(Path.Combine(bundleDir, "_redaction_report.md"));
        var allLogs = string.Join(Environment.NewLine, loggerProvider.Messages);

        string[] forbiddenPii =
        [
            rawUser1, rawUser2, rawPesel, rawNip, rawRegon,
            rawIban, rawIdCard, rawPhone, rawEmail, rawCity
        ];

        foreach (var secret in forbiddenPii)
        {
            Assert.DoesNotContain(secret, reportContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, allLogs, StringComparison.OrdinalIgnoreCase);
        }

        // Verify skipped PDF was never downloaded.
        Assert.Equal(["https://jira.local/img1"], jiraClient.DownloadedUrls);
        Assert.Equal(["https://confluence.local/cimg1"], confluenceClient.DownloadedUrls);

        // Verify zero raw image bytes exist anywhere on disk under _tempRoot.
        var allExportedFiles = Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(allExportedFiles);
        foreach (var file in allExportedFiles)
        {
            var bytes = await File.ReadAllBytesAsync(file);
            Assert.False(
                bytes.AsSpan().IndexOf(rawImageMarker) >= 0,
                $"Raw unredacted image bytes leaked to disk at '{file}'.");
        }

        // Verify redacted images exist only in _quarantine_images/ with _REDACTED suffix.
        Assert.True(File.Exists(Path.Combine(bundleDir, "_quarantine_images", "Jira", "RODO-1", "dowod_skan_REDACTED.png")));
        Assert.True(File.Exists(Path.Combine(bundleDir, "_quarantine_images", "Confluence", "42_procedura", "ekran_REDACTED.png")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(bundleDir, "ready_for_claude"), "*.png", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedImageRedaction_DiscardsRawBytesWithoutPersistingToDisk()
    {
        var rawImageMarker = "RAW_IMAGE_MUST_NOT_HIT_DISK_98765"u8.ToArray();
        var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(loggerProvider);
        });

        var failingPresidio = new FakePresidioClient(
            analyzer: _ => [],
            ocrExtractor: (_, _) => throw new HttpRequestException("Simulated OCR container error"));

        var pipeline = new AnonymizerPipeline(
            failingPresidio,
            new DeterministicRedactor(),
            CompiledAllowlist.Empty,
            new FakeJiraClient(rawImageMarker),
            new FakeConfluenceClient(rawImageMarker),
            Options.Create(new PresidioOptions()),
            Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot }),
            loggerFactory.CreateLogger<AnonymizerPipeline>());

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "ERR-1",
                Summary = "Błąd OCR",
                Description = "Brak danych",
                Attachments =
                [
                    new JiraAttachmentModel { Id = "i1", FileName = "secret.png", ContentUrl = "https://jira.local/i1", SizeBytes = rawImageMarker.Length, IsImage = true }
                ]
            }
        };

        var bundle = await pipeline.SanitizeBundleAsync(issues, new ConfluenceFetchResult(), "status = \"ToDo\"", new DateOnly(2026, 12, 27));
        Assert.Empty(bundle.RedactedImages);
        Assert.Equal(1, bundle.RedactionSummary.FailedImageRedactionsCount);

        var exporter = new MarkdownExporter(
            new QuarantineService(loggerFactory.CreateLogger<QuarantineService>()),
            Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot }),
            loggerFactory.CreateLogger<MarkdownExporter>());
        var bundleDir = await exporter.ExportAsync(bundle);

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(bundleDir, "_quarantine_images"), "*", SearchOption.AllDirectories));
        var taskMd = await File.ReadAllTextAsync(Path.Combine(bundleDir, "ready_for_claude", "Jira", "ERR-1", "ERR-1_task.md"));
        Assert.Contains("[Pominięto załącznik: secret.png — sprawdź ręcznie]", taskMd);
    }

    [Fact]
    public async Task PublishService_BlocksAllPlaceholdersEvenInDryRun()
    {
        var bundleDir = Path.Combine(_tempRoot, "2026-12-27");
        var issueDir = Path.Combine(bundleDir, "ready_for_claude", "Jira", "SEC-10");
        Directory.CreateDirectory(issueDir);

        var taskFile = Path.Combine(issueDir, "SEC-10_task.md");
        await File.WriteAllTextAsync(taskFile, """
            ---
            type: jira_issue
            key: SEC-10
            ---

            Zadanie dla [Użytkownik_1]: [PESEL] [NIP] [REGON] [IBAN] [DOWOD_OSOBISTY] [TELEFON] [EMAIL] [PERSON] [LOCATION] [NRP]
            Załącznik: [Pominięto załącznik: dane.pdf — sprawdź ręcznie]
            Zakres: [Link poza zakresem eksportu (poziom >2): Tajna strona]
            """);

        var stubJira = new FakeJiraClient([]);
        var publishService = new PublishService(
            new PlaceholderScanner(),
            new WikiMarkupConverter(),
            stubJira,
            NullLogger<PublishService>.Instance);

        var results = await publishService.PublishAsync(taskFile, bundleDir, dryRun: true);
        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Equal(13, result.Violations.Count);
        Assert.Equal(0, stubJira.WriteCallsCount);
    }

    [Fact]
    public void ImageRedactorPythonService_IsRamOnlyAndPinsOnlyAllowedDependencies()
    {
        var reqPath = Path.Combine(RepoRoot, "docker", "image-redactor", "requirements.txt");
        var packages = File.ReadAllLines(reqPath)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#'))
            .ToList();

        Assert.Equal(
            [
                "fastapi==0.115.6",
                "uvicorn==0.34.0",
                "python-multipart==0.0.20",
                "pillow==11.1.0",
                "pytesseract==0.3.13"
            ],
            packages);

        var appPy = File.ReadAllText(Path.Combine(RepoRoot, "docker", "image-redactor", "app.py"));
        Assert.Contains("io.BytesIO", appPy, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?<!\.)\bopen\s*\(", appPy);
        Assert.DoesNotContain("tempfile", appPy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shutil", appPy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("write_bytes", appPy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("write_text", appPy, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SingleSourceOfTruth_TP4CleanDiagram_ProducesZeroRedactions()
    {
        const string ocrText =
            "Schemat procesu: Obsługa wniosku o zwrot nadpłaty (v1.2)\n" +
            "1. Rejestracja 2. Walidacja 3. Weryfikacja w KSeF / MF\n" +
            "Błąd walidacji ERR-402\n" +
            "4. Generowanie przelewu Elixir / NBP\n" +
            "Uwaga techniczna do refinementu";

        var words = TokenizeOcrWords(ocrText);
        var rawBytes = "CLEAN_DIAGRAM_PNG_BYTES"u8.ToArray();
        var applyBoxesCalled = false;

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                // Simulate noisy Polish NER false positives that must be blocked by allowlist / min length / threshold.
                var hits = new List<PresidioEntityMatch>();
                AddMatch(hits, text, "KSeF", "PERSON", 0.91);
                AddMatch(hits, text, "MF", "LOCATION", 0.95);
                AddMatch(hits, text, "NBP", "LOCATION", 0.92);
                AddMatch(hits, text, "Walidacja", "PERSON", 0.88);
                AddMatch(hits, text, "Generowanie", "LOCATION", 0.85);
                AddMatch(hits, text, "Uwaga", "PERSON", 0.80);
                AddMatch(hits, text, "ERR-402", "PERSON", 0.55); // below 0.75 threshold
                return hits;
            },
            ocrExtractor: (_, _) => new OcrExtractResult(ocrText, words, 1200, 620),
            applyBoxes: (_, _, _, _) =>
            {
                applyBoxesCalled = true;
                return "SHOULD_NOT_BE_CALLED"u8.ToArray();
            });

        var pipeline = CreateAuditPipeline(fakePresidio, rawBytes);
        var bundle = await pipeline.SanitizeBundleAsync(
            [
                new JiraIssueModel
                {
                    Key = "TP-4",
                    Summary = "Schemat procesu",
                    Description = "Opis",
                    Attachments = [new JiraAttachmentModel { Id = "a4", FileName = "schemat_procesu.png", ContentUrl = "https://jira.local/a4", SizeBytes = rawBytes.Length, IsImage = true }]
                }
            ],
            new ConfluenceFetchResult(),
            "status = \"ToDo\"",
            new DateOnly(2026, 12, 27));

        Assert.False(applyBoxesCalled);
        Assert.Equal(0, bundle.RedactionSummary.RedactedImagesCount);
        Assert.DoesNotContain(bundle.RedactionSummary.Records, r => r.Layer == RedactionLayer.Layer4ImageOcr && r.SourceId == "TP-4");
        var exported = Assert.Single(bundle.RedactedImages);
        Assert.Equal(rawBytes, exported.RedactedBytes);
    }

    [Fact]
    public async Task SingleSourceOfTruth_TP3FormError_RedactsExact7PiiEntitiesAndPreservesNonPii()
    {
        const string ocrText =
            "Imię i nazwisko: Jan Kowalski\n" +
            "Numer PESEL: 44051401359\n" +
            "Numer NIP: 526-104-08-28\n" +
            "Numer rachunku (IBAN): PL 61 1090 1014 0000 0712 1981 2874\n" +
            "Adres e-mail: jan.kowalski@example.pl\n" +
            "Telefon kontaktowy: +48 601 202 303\n" +
            "Adres zamieszkania: ul. Długa 10, 80-827 Gdańsk\n" +
            "ID transakcji (bez PII): 12345678901\n" +
            "Kwota zwrotu: 1 450,00 PLN";

        var words = TokenizeOcrWords(ocrText);
        var rawBytes = "TP3_FORM_PNG_BYTES"u8.ToArray();
        IReadOnlyList<BoundingBox> capturedBoxes = [];

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                var hits = new List<PresidioEntityMatch>();
                AddMatch(hits, text, "Jan Kowalski", "PERSON", 0.96);
                AddMatch(hits, text, "Telefon kontaktowy", "PERSON", 0.85); // allowlisted phrase
                AddMatch(hits, text, "Numer", "PERSON", 0.82); // allowlisted
                AddMatch(hits, text, "Gdańsk", "LOCATION", 0.91); // inside Layer 2 ADDRESS span
                return hits;
            },
            ocrExtractor: (_, _) => new OcrExtractResult(ocrText, words, 1100, 720),
            applyBoxes: (_, _, boxes, _) =>
            {
                capturedBoxes = boxes;
                return "TP3_REDACTED_PNG"u8.ToArray();
            });

        var pipeline = CreateAuditPipeline(fakePresidio, rawBytes);
        var bundle = await pipeline.SanitizeBundleAsync(
            [
                new JiraIssueModel
                {
                    Key = "TP-3",
                    Summary = "Błąd formularza",
                    Description = "Opis",
                    Attachments = [new JiraAttachmentModel { Id = "a3", FileName = "blad_formularza.png", ContentUrl = "https://jira.local/a3", SizeBytes = rawBytes.Length, IsImage = true }]
                }
            ],
            new ConfluenceFetchResult(),
            "status = \"ToDo\"",
            new DateOnly(2026, 12, 27));

        var ocrRecords = bundle.RedactionSummary.Records
            .Where(r => r.Layer == RedactionLayer.Layer4ImageOcr && r.SourceId == "TP-3" && r.FieldName == "Image.Ocr")
            .Select(r => r.EntityType)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["ADDRESS", "EMAIL", "IBAN", "NIP", "PERSON", "PESEL", "PHONE"], ocrRecords);
        Assert.Equal(1, bundle.RedactionSummary.RedactedImagesCount);

        var boxedWords = words.Where(w => capturedBoxes.Contains(new BoundingBox(w.X, w.Y, w.Width, w.Height)))
            .Select(w => w.Text)
            .ToList();

        // All PII tokens must be boxed.
        foreach (var mustRedact in new[] { "Jan", "Kowalski", "44051401359", "526-104-08-28", "PL", "61", "2874", "jan.kowalski@example.pl", "601", "202", "303", "Długa", "80-827", "Gdańsk" })
        {
            Assert.Contains(mustRedact, boxedWords);
        }

        // Non-PII transaction ID, amount, and field labels must remain untouched.
        foreach (var mustPreserve in new[] { "12345678901", "450,00", "PLN", "Imię", "PESEL:", "NIP:", "Telefon", "Kwota" })
        {
            Assert.DoesNotContain(mustPreserve, boxedWords);
        }
    }

    [Fact]
    public async Task SingleSourceOfTruth_ConfluenceMockup_RedactsExact4PiiEntitiesAndPreservesAllowlistedInstitutions()
    {
        const string ocrText =
            "Jednostka obsługująca: Urząd Skarbowy w Olsztynie / Ministerstwo Finansów\n" +
            "Moduł KSeF / NBP\n" +
            "Wnioskodawca: Anna Nowak\n" +
            "Adres korespondencyjny: ul. Marszałkowska 100, 00-590 Warszawa\n" +
            "Telefon kontaktowy: +48 601 202 303\n" +
            "Numer dokumentu: ABC 123456";

        var words = TokenizeOcrWords(ocrText);
        var rawBytes = "CONF_MOCKUP_PNG_BYTES"u8.ToArray();
        IReadOnlyList<BoundingBox> capturedBoxes = [];

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                var hits = new List<PresidioEntityMatch>();
                AddMatch(hits, text, "Olsztynie", "LOCATION", 0.96); // context-allowlisted inside Urząd Skarbowy w Olsztynie
                AddMatch(hits, text, "Ministerstwo Finansów", "PERSON", 0.90); // allowlisted
                AddMatch(hits, text, "KSeF", "LOCATION", 0.89); // allowlisted
                AddMatch(hits, text, "NBP", "LOCATION", 0.93); // allowlisted
                AddMatch(hits, text, "Wnioskodawca", "PERSON", 0.88); // allowlisted
                AddMatch(hits, text, "Anna Nowak", "PERSON", 0.97); // real PII!
                AddMatch(hits, text, "Warszawa", "LOCATION", 0.95); // covered by Layer 2 ADDRESS
                return hits;
            },
            ocrExtractor: (_, _) => new OcrExtractResult(ocrText, words, 1100, 640),
            applyBoxes: (_, _, boxes, _) =>
            {
                capturedBoxes = boxes;
                return "CONF_REDACTED_PNG"u8.ToArray();
            });

        var pipeline = CreateAuditPipeline(fakePresidio, rawBytes);
        var bundle = await pipeline.SanitizeBundleAsync(
            [],
            new ConfluenceFetchResult
            {
                Pages =
                [
                    new ConfluencePageModel
                    {
                        PageId = "491521",
                        SpaceKey = "FIN",
                        Title = "Słownik pól i walidacji",
                        Slug = "slownik-pol-i-walidacji",
                        Depth = 1,
                        Attachments = [new ConfluenceAttachmentModel { Id = "ca1", FileName = "makieta_confluence.png", DownloadUrl = "https://confluence.local/ca1", SizeBytes = rawBytes.Length, IsImage = true }]
                    }
                ]
            },
            "status = \"ToDo\"",
            new DateOnly(2026, 12, 27));

        var ocrRecords = bundle.RedactionSummary.Records
            .Where(r => r.Layer == RedactionLayer.Layer4ImageOcr && r.SourceId == "CONF-491521" && r.FieldName == "Image.Ocr")
            .Select(r => r.EntityType)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["ADDRESS", "PERSON", "PHONE", "PL_ID_CARD"], ocrRecords);
        Assert.Equal(1, bundle.RedactionSummary.RedactedImagesCount);

        var boxedWords = words.Where(w => capturedBoxes.Contains(new BoundingBox(w.X, w.Y, w.Width, w.Height)))
            .Select(w => w.Text)
            .ToList();

        foreach (var mustRedact in new[] { "Anna", "Nowak", "Marszałkowska", "00-590", "Warszawa", "601", "202", "303", "ABC", "123456" })
        {
            Assert.Contains(mustRedact, boxedWords);
        }

        foreach (var mustPreserve in new[] { "Urząd", "Skarbowy", "Olsztynie", "Ministerstwo", "Finansów", "KSeF", "NBP", "Wnioskodawca:", "Telefon" })
        {
            Assert.DoesNotContain(mustPreserve, boxedWords);
        }
    }

    private AnonymizerPipeline CreateAuditPipeline(IPresidioClient presidioClient, byte[] rawBytes)
    {
        var loader = new AllowlistLoader(NullLogger<AllowlistLoader>.Instance);
        return new AnonymizerPipeline(
            presidioClient,
            new DeterministicRedactor(),
            loader,
            new FakeJiraClient(rawBytes),
            new FakeConfluenceClient(rawBytes),
            Options.Create(new PresidioOptions
            {
                AllowlistPath = Path.Combine(RepoRoot, "allowlist.yaml"),
                ScoreThreshold = 0.75,
                Entities = ["PERSON", "LOCATION"],
                OcrPaddingPx = 3
            }),
            Options.Create(new ExportOptions { OutputRootDirectory = _tempRoot }),
            NullLogger<AnonymizerPipeline>.Instance);
    }

    private static void AddMatch(List<PresidioEntityMatch> hits, string text, string needle, string entityType, double score)
    {
        var idx = text.IndexOf(needle, StringComparison.Ordinal);
        if (idx >= 0)
        {
            hits.Add(new PresidioEntityMatch(entityType, idx, idx + needle.Length, score));
        }
    }

    private static List<OcrWordBox> TokenizeOcrWords(string text)
    {
        var words = new List<OcrWordBox>();
        var idx = 0;
        var y = 10;
        var x = 10;

        foreach (Match match in Regex.Matches(text, @"[^\s]+"))
        {
            if (text[idx..match.Index].Contains('\n'))
            {
                y += 30;
                x = 10;
            }

            words.Add(new OcrWordBox(match.Value, match.Index, match.Index + match.Length, x, y, Math.Max(10, match.Length * 8), 20, 95.0));
            x += Math.Max(14, match.Length * 8 + 6);
            idx = match.Index + match.Length;
        }

        return words;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JiraConnector.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate JiraConnector.sln repository root.");
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                    if (exception is not null)
                    {
                        messages.Add(exception.ToString());
                    }
                }
            }
        }
    }

    private sealed class FakePresidioClient(
        Func<string, IReadOnlyList<PresidioEntityMatch>> analyzer,
        Func<byte[], string, OcrExtractResult>? ocrExtractor = null,
        Func<byte[], string, IReadOnlyList<BoundingBox>, int, byte[]>? applyBoxes = null,
        Func<byte[], string, byte[]>? imageRedactor = null) : IPresidioClient
    {
        public Task<IReadOnlyList<PresidioEntityMatch>> AnalyzeTextAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(analyzer(text));

        public Task<OcrExtractResult> ExtractOcrAsync(byte[] imageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult((ocrExtractor ?? ((_, _) => new OcrExtractResult(string.Empty, [], 0, 0)))(imageBytes, fileName));

        public Task<byte[]> ApplyRedactionBoxesAsync(
            byte[] imageBytes,
            string fileName,
            IReadOnlyList<BoundingBox> boxes,
            int padding = 3,
            CancellationToken cancellationToken = default)
            => Task.FromResult((applyBoxes ?? ((bytes, _, _, _) => bytes))(imageBytes, fileName, boxes, padding));

        public Task<byte[]> RedactImageAsync(byte[] rawImageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult((imageRedactor ?? ((bytes, _) => bytes))(rawImageBytes, fileName));

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeJiraClient(byte[] imageBytes) : IJiraClient
    {
        public List<string> DownloadedUrls { get; } = [];
        public int WriteCallsCount { get; private set; }

        public Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(string? jqlOverride = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<JiraIssueModel>>([]);

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string contentUrl, CancellationToken cancellationToken = default)
        {
            DownloadedUrls.Add(contentUrl);
            return Task.FromResult(imageBytes);
        }

        public Task UpdateIssueDescriptionAsync(string issueKey, string jiraWikiDescription, CancellationToken cancellationToken = default)
        {
            WriteCallsCount++;
            return Task.CompletedTask;
        }

        public Task AddCommentAsync(string issueKey, string jiraWikiComment, CancellationToken cancellationToken = default)
        {
            WriteCallsCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConfluenceClient(byte[] imageBytes) : IConfluenceClient
    {
        public List<string> DownloadedUrls { get; } = [];

        public Task<ConfluenceFetchResult> FetchLinkedPagesAsync(IReadOnlyList<JiraIssueModel> jiraIssues, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConfluenceFetchResult());

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string downloadUrl, CancellationToken cancellationToken = default)
        {
            DownloadedUrls.Add(downloadUrl);
            return Task.FromResult(imageBytes);
        }
    }
}
