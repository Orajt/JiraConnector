using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Confluence;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.Models.Jira;
using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class AnonymizerPipelineTests
{
    [Fact]
    public async Task Allowlist_NeverDisablesLayer2DeterministicRules()
    {
        const string pesel = "44051401359";
        const string nip = "526-104-08-28";
        const string regon = "123456785";
        const string iban = "PL 61 1090 1014 0000 0712 1981 2874";
        const string idCard = "ABC 123456";
        const string phone = "+48 601 202 303";
        const string email = "jan.kowalski@example.pl";
        const string address = "ul. Długa 14/5, 80-827 Gdańsk";

        var hostileAllowlist = AllowlistLoader.Compile(new AllowlistConfig
        {
            Exact = [pesel, nip, regon, iban, idCard, phone, email, address],
            Regex = [".*"]
        });

        var pipeline = CreatePipeline(new FakePresidioClient(_ => []), hostileAllowlist);
        var summary = new RedactionSummary();

        var input = $"PESEL {pesel} | NIP {nip} | REGON {regon} | IBAN {iban} | Dowód {idCard} | Tel {phone} | Mail {email} | Adres {address}";
        var output = await pipeline.AnonymizeTextAsync(input, "SEC-1", "Description", summary);

        Assert.Equal(
            "PESEL [PESEL] | NIP [NIP] | REGON [REGON] | IBAN [IBAN] | Dowód [DOWOD_OSOBISTY] | Tel [TELEFON] | Mail [EMAIL] | Adres [ADRES]",
            output);

        foreach (var secret in new[] { pesel, nip, regon, iban, idCard, phone, email, address })
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }

        Assert.Equal(8, summary.CountsByLayer[RedactionLayer.Layer2Deterministic]);
    }

    [Fact]
    public void ResolveOverlaps_HigherScoreWinsAndLongerSpanBreaksTies()
    {
        var matches = new List<PresidioEntityMatch>
        {
            new("LOCATION", 0, 12, 0.70),
            new("PERSON", 0, 12, 0.92),
            new("LOCATION", 20, 25, 0.80),
            new("LOCATION", 20, 30, 0.80)
        };

        var resolved = AnonymizerPipeline.ResolveOverlaps(matches);

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, m => m is { EntityType: "PERSON", Start: 0, End: 12, Score: 0.92 });
        Assert.Contains(resolved, m => m is { EntityType: "LOCATION", Start: 20, End: 30, Score: 0.80 });
    }

    [Fact]
    public async Task Layer3_AppliesThresholdMinLengthEntityFilterAndContextAllowlist()
    {
        // "Jan Kowalski w Urząd Skarbowy w Olsztynie i AB oraz Warszawa."
        const string input = "Jan Kowalski w Urząd Skarbowy w Olsztynie i AB oraz Warszawa.";

        var allowlist = AllowlistLoader.Compile(new AllowlistConfig
        {
            Regex = [@"(?i)\bUrz[ąę]d\w*\s+Skarbow\w*(?:\s+w\s+[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+)?\b"]
        });

        var fakePresidio = new FakePresidioClient(_ =>
        [
            new PresidioEntityMatch("LOCATION", 0, 12, 0.76), // loses to higher score PERSON
            new PresidioEntityMatch("PERSON", 0, 12, 0.95),   // kept
            new PresidioEntityMatch("LOCATION", input.IndexOf("Olsztynie", StringComparison.Ordinal), input.IndexOf("Olsztynie", StringComparison.Ordinal) + 9, 0.90), // suppressed by context "Urząd Skarbowy w Olsztynie"
            new PresidioEntityMatch("PERSON", input.IndexOf("AB", StringComparison.Ordinal), input.IndexOf("AB", StringComparison.Ordinal) + 2, 0.95), // suppressed (< 3 chars)
            new PresidioEntityMatch("NRP", input.IndexOf("Warszawa", StringComparison.Ordinal), input.IndexOf("Warszawa", StringComparison.Ordinal) + 8, 0.99), // suppressed (entity not in [PERSON, LOCATION])
            new PresidioEntityMatch("LOCATION", input.IndexOf("Warszawa", StringComparison.Ordinal), input.IndexOf("Warszawa", StringComparison.Ordinal) + 8, 0.74), // suppressed (< 0.75 threshold)
            new PresidioEntityMatch("LOCATION", input.IndexOf("Warszawa", StringComparison.Ordinal), input.IndexOf("Warszawa", StringComparison.Ordinal) + 8, 0.81)  // kept
        ]);

        var pipeline = CreatePipeline(fakePresidio, allowlist);
        var summary = new RedactionSummary();

        var result = await pipeline.AnonymizeTextAsync(input, "PROJ-10", "Description", summary);

        Assert.Equal("[PERSON] w Urząd Skarbowy w Olsztynie i AB oraz [LOCATION].", result);
        Assert.Equal(2, summary.Records.Count);
        Assert.All(summary.Records, r => Assert.Equal(RedactionLayer.Layer3PresidioNlp, r.Layer));
    }

    [Fact]
    public async Task Layer2_TakesPriorityOverOverlappingLayer3Span()
    {
        const string input = "NIP 526-104-08-28 wysłał Jan Kowalski.";
        var fakePresidio = new FakePresidioClient(text =>
        [
            new PresidioEntityMatch("LOCATION", 4, 17, 0.99), // overlaps NIP — MUST lose to Layer 2
            new PresidioEntityMatch("PERSON", text.IndexOf("Jan Kowalski", StringComparison.Ordinal), text.IndexOf("Jan Kowalski", StringComparison.Ordinal) + 12, 0.92)
        ]);

        var pipeline = CreatePipeline(fakePresidio, CompiledAllowlist.Empty);
        var summary = new RedactionSummary();

        var output = await pipeline.AnonymizeTextAsync(input, "PROJ-11", "Description", summary);

        Assert.Equal("NIP [NIP] wysłał [PERSON].", output);
        Assert.Contains(summary.Records, r => r is { Layer: RedactionLayer.Layer2Deterministic, EntityType: "NIP" });
        Assert.Contains(summary.Records, r => r is { Layer: RedactionLayer.Layer3PresidioNlp, EntityType: "PERSON" });
    }

    [Fact]
    public async Task Layer3_DoesNotCorruptLayer1AndLayer2Placeholders()
    {
        const string input = "[Użytkownik_1] przesłał [PESEL].";
        var fakePresidio = new FakePresidioClient(text =>
        {
            var userStart = text.IndexOf("Użytkownik", StringComparison.Ordinal);
            var peselTagStart = text.IndexOf("[PESEL]", StringComparison.Ordinal) + 1;
            return
            [
                new PresidioEntityMatch("PERSON", userStart, userStart + "Użytkownik".Length, 0.99),
                new PresidioEntityMatch("LOCATION", peselTagStart, peselTagStart + "PESEL".Length, 0.99)
            ];
        });

        var pipeline = CreatePipeline(fakePresidio, CompiledAllowlist.Empty);
        var summary = new RedactionSummary();

        var output = await pipeline.AnonymizeTextAsync(input, "PROJ-12", "Comment.Body", summary);

        Assert.Equal(input, output);
        Assert.Empty(summary.Records);
    }

    [Fact]
    public async Task ImageOcrPipeline_MapsMultiWordIbanPersonAndAddressBoxesAndReportsExactCounts()
    {
        // Build OCR text and exact word boxes for:
        // "IBAN: PL 61 1090 1014 0000 0712 1981 2874 Jan Kowalski ul. Długa 14/5, 80-827 Gdańsk"
        const string ocrText = "IBAN: PL 61 1090 1014 0000 0712 1981 2874 Jan Kowalski ul. Długa 14/5, 80-827 Gdańsk";
        var words = BuildWordBoxes(ocrText);
        var rawImageBytes = new byte[] { 10, 20, 30 };
        var redactedPng = new byte[] { 99, 88, 77 };

        IReadOnlyList<BoundingBox>? capturedBoxes = null;
        int? capturedPadding = null;

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                var janStart = text.IndexOf("Jan Kowalski", StringComparison.Ordinal);
                return janStart < 0
                    ? []
                    : [new PresidioEntityMatch("PERSON", janStart, janStart + "Jan Kowalski".Length, 0.93)];
            },
            ocrExtractor: (_, _) => new OcrExtractResult(ocrText, words, 1000, 400),
            applyBoxes: (_, _, boxes, padding) =>
            {
                capturedBoxes = boxes;
                capturedPadding = padding;
                return redactedPng;
            });

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-200",
                Summary = "Obraz z wielowyrazowym PII",
                Attachments =
                [
                    new JiraAttachmentModel
                    {
                        Id = "img1",
                        FileName = "form.png",
                        ContentUrl = "https://jira.local/img1",
                        SizeBytes = rawImageBytes.Length,
                        IsImage = true
                    }
                ]
            }
        };

        var pipeline = CreatePipeline(fakePresidio, CompiledAllowlist.Empty, new FakeJiraClient(rawImageBytes));
        var bundle = await pipeline.SanitizeBundleAsync(issues, new ConfluenceFetchResult(), "jql", new DateOnly(2026, 12, 27));

        Assert.NotNull(capturedBoxes);
        Assert.Equal(3, capturedPadding);

        // Expect: 8 words for "PL 61 1090 1014 0000 0712 1981 2874" + 2 words for "Jan Kowalski" + 5 words for "ul. Długa 14/5, 80-827 Gdańsk" = 15 boxes.
        // "IBAN:" label must NOT be redacted.
        Assert.Equal(15, capturedBoxes.Count);
        Assert.DoesNotContain(capturedBoxes, b => b.X == words[0].X);

        var img = Assert.Single(bundle.RedactedImages);
        Assert.Equal(redactedPng, img.RedactedBytes);
        Assert.Equal(1, bundle.RedactionSummary.RedactedImagesCount);

        var ocrRecords = bundle.RedactionSummary.Records.Where(r => r.Layer == RedactionLayer.Layer4ImageOcr).ToList();
        Assert.Equal(3, ocrRecords.Count);
        Assert.Contains(ocrRecords, r => r.EntityType == "IBAN");
        Assert.Contains(ocrRecords, r => r.EntityType == "PERSON");
        Assert.Contains(ocrRecords, r => r.EntityType == "ADDRESS");

        // Zero raw PII leakage in summary records.
        var serialized = string.Join("|", ocrRecords.Select(r => r.ToString()));
        Assert.DoesNotContain("Jan Kowalski", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1090", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Długa", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ImageOcrPipeline_CleanImage_ProducesZeroBoxesZeroApplyCallsAndZeroOcrRecords()
    {
        const string cleanText = "Formularz: Walidacja kwota 1 450,00 PLN Urząd Skarbowy w Olsztynie";
        var words = BuildWordBoxes(cleanText);
        var rawImageBytes = new byte[] { 1, 2, 3, 4 };
        var applyCalls = 0;

        var repoAllowlist = new AllowlistLoader(NullLogger<AllowlistLoader>.Instance)
            .LoadFromFile(FindRepoAllowlistPath());

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                var cityStart = text.IndexOf("Olsztynie", StringComparison.Ordinal);
                return cityStart < 0
                    ? []
                    : [new PresidioEntityMatch("LOCATION", cityStart, cityStart + "Olsztynie".Length, 0.91)];
            },
            ocrExtractor: (_, _) => new OcrExtractResult(cleanText, words, 800, 200),
            applyBoxes: (_, _, _, _) =>
            {
                applyCalls++;
                return [9, 9, 9];
            });

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-201",
                Summary = "Czysty obraz",
                Attachments =
                [
                    new JiraAttachmentModel
                    {
                        Id = "img2",
                        FileName = "clean.png",
                        ContentUrl = "https://jira.local/img2",
                        SizeBytes = rawImageBytes.Length,
                        IsImage = true
                    }
                ]
            }
        };

        var pipeline = CreatePipeline(fakePresidio, repoAllowlist, new FakeJiraClient(rawImageBytes));
        var bundle = await pipeline.SanitizeBundleAsync(issues, new ConfluenceFetchResult(), "jql", new DateOnly(2026, 12, 27));

        Assert.Equal(0, applyCalls);
        Assert.Equal(0, bundle.RedactionSummary.RedactedImagesCount);
        Assert.DoesNotContain(bundle.RedactionSummary.Records, r => r.Layer == RedactionLayer.Layer4ImageOcr);

        var img = Assert.Single(bundle.RedactedImages);
        Assert.Equal(rawImageBytes, img.RedactedBytes);
    }

    [Fact]
    public async Task SanitizeBundleAsync_AppliesAllLayersAndLeaksZeroRawPiiInSummary()
    {
        const string rawUser1 = "Jan Kowalski";
        const string rawUser2 = "Anna Nowak";
        const string rawPesel = "44051401359";
        const string rawEmail = "anna.nowak@example.gov.pl";
        var rawImageBytes = new byte[] { 1, 2, 3, 4 };
        var redactedImageBytes = new byte[] { 9, 9, 9, 9 };

        var issues = new List<JiraIssueModel>
        {
            new()
            {
                Key = "FIN-100",
                Summary = "Zadanie testowe",
                Description = $"PESEL {rawPesel}, autor {rawUser1}.",
                Reporter = rawUser1,
                Comments =
                [
                    new JiraCommentModel
                    {
                        Id = "1",
                        Author = rawUser2,
                        Body = $"Kontakt: {rawEmail}"
                    }
                ],
                Attachments =
                [
                    new JiraAttachmentModel
                    {
                        Id = "a1",
                        FileName = "screen.png",
                        ContentUrl = "https://jira.local/a1",
                        SizeBytes = rawImageBytes.Length,
                        IsImage = true
                    },
                    new JiraAttachmentModel
                    {
                        Id = "a2",
                        FileName = "dane_osobowe.pdf",
                        ContentUrl = "https://jira.local/a2",
                        SizeBytes = 1024,
                        IsImage = false
                    }
                ]
            }
        };

        var confluence = new ConfluenceFetchResult
        {
            Pages =
            [
                new ConfluencePageModel
                {
                    PageId = "555",
                    Title = "Architektura",
                    Slug = "architektura",
                    Depth = 1,
                    Author = rawUser2,
                    MarkdownBody = "Opis dla ePUAP-ie.",
                    Comments =
                    [
                        new ConfluenceCommentModel
                        {
                            Id = "c1",
                            Author = rawUser1,
                            MarkdownBody = "OK"
                        }
                    ]
                }
            ]
        };

        var fakePresidio = new FakePresidioClient(
            analyzer: text =>
            {
                var list = new List<PresidioEntityMatch>();
                var idx = text.IndexOf(rawUser1, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    list.Add(new PresidioEntityMatch("PERSON", idx, idx + rawUser1.Length, 0.90));
                }

                var epuapIdx = text.IndexOf("ePUAP-ie", StringComparison.Ordinal);
                if (epuapIdx >= 0)
                {
                    list.Add(new PresidioEntityMatch("LOCATION", epuapIdx, epuapIdx + "ePUAP-ie".Length, 0.85));
                }

                return list;
            },
            ocrExtractor: (_, _) =>
            {
                var txt = $"PESEL {rawPesel}";
                return new OcrExtractResult(txt, BuildWordBoxes(txt), 400, 100);
            },
            applyBoxes: (_, _, _, _) => redactedImageBytes);

        var allowlist = AllowlistLoader.Compile(new AllowlistConfig
        {
            Regex = [@"(?i)\bePUAP(?:-[a-złąćęłńóśźż]+)?\b"]
        });

        var jiraClient = new FakeJiraClient(rawImageBytes);
        var confluenceClient = new FakeConfluenceClient(rawImageBytes);
        var pipeline = CreatePipeline(fakePresidio, allowlist, jiraClient, confluenceClient);

        var bundle = await pipeline.SanitizeBundleAsync(
            issues,
            confluence,
            "status IN (\"ToRefinement\")",
            new DateOnly(2026, 12, 27));

        Assert.Equal("[Użytkownik_1]", bundle.JiraIssues[0].Reporter);
        Assert.Equal("[Użytkownik_2]", bundle.JiraIssues[0].Comments[0].Author);
        Assert.Equal("[Użytkownik_2]", bundle.Confluence.Pages[0].Author);
        Assert.Equal("[Użytkownik_1]", bundle.Confluence.Pages[0].Comments[0].Author);
        Assert.Equal(2, bundle.RedactionSummary.PseudonymizedUsersCount);

        Assert.Equal("PESEL [PESEL], autor [PERSON].", bundle.JiraIssues[0].Description);
        Assert.Equal("Kontakt: [EMAIL]", bundle.JiraIssues[0].Comments[0].Body);
        Assert.Equal("Opis dla ePUAP-ie.", bundle.Confluence.Pages[0].MarkdownBody);

        var redactedImage = Assert.Single(bundle.RedactedImages);
        Assert.Equal("Jira", redactedImage.SourceCategory);
        Assert.Equal("FIN-100", redactedImage.SourceFolder);
        Assert.Equal("screen.png", redactedImage.OriginalFileName);
        Assert.Equal("screen_REDACTED.png", redactedImage.RedactedFileName);
        Assert.Equal(redactedImageBytes, redactedImage.RedactedBytes);
        Assert.Equal(1, bundle.RedactionSummary.RedactedImagesCount);
        Assert.Equal(1, bundle.RedactionSummary.SkippedNonImageAttachmentsCount);
        Assert.Equal(["https://jira.local/a1"], jiraClient.DownloadedUrls);

        var serializedRecords = string.Join(" | ", bundle.RedactionSummary.Records.Select(r => r.ToString()));
        foreach (var rawPii in new[] { rawUser1, rawUser2, rawPesel, rawEmail, "dane_osobowe.pdf" })
        {
            Assert.DoesNotContain(rawPii, serializedRecords, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AddPiiEngineServices_RegistersExpectedServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<PresidioOptions>(_ => { });
        services.Configure<ExportOptions>(_ => { });
        services.AddSingleton<IJiraClient>(new FakeJiraClient([]));
        services.AddSingleton<IConfluenceClient>(new FakeConfluenceClient([]));
        services.AddPiiEngineServices();

        using var provider = services.BuildServiceProvider(validateScopes: true);
        Assert.NotNull(provider.GetRequiredService<DeterministicRedactor>());
        Assert.NotNull(provider.GetRequiredService<AllowlistLoader>());
        Assert.NotNull(provider.GetRequiredService<IPresidioClient>());
        Assert.NotNull(provider.GetRequiredService<IAnonymizerPipeline>());
    }

    private static List<OcrWordBox> BuildWordBoxes(string text)
    {
        var boxes = new List<OcrWordBox>();
        var idx = 0;
        var x = 10;
        foreach (var part in text.Split(' '))
        {
            var start = text.IndexOf(part, idx, StringComparison.Ordinal);
            var end = start + part.Length;
            var width = Math.Max(10, part.Length * 8);
            boxes.Add(new OcrWordBox(part, start, end, x, 20, width, 16, 95.0));
            x += width + 6;
            idx = end;
        }

        return boxes;
    }

    private static string FindRepoAllowlistPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "allowlist.yaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate repository allowlist.yaml.");
    }

    private static AnonymizerPipeline CreatePipeline(
        IPresidioClient presidioClient,
        CompiledAllowlist allowlist,
        IJiraClient? jiraClient = null,
        IConfluenceClient? confluenceClient = null)
    {
        return new AnonymizerPipeline(
            presidioClient,
            new DeterministicRedactor(),
            allowlist,
            jiraClient ?? new FakeJiraClient([]),
            confluenceClient ?? new FakeConfluenceClient([]),
            Options.Create(new PresidioOptions()),
            Options.Create(new ExportOptions()),
            NullLogger<AnonymizerPipeline>.Instance);
    }

    private sealed class FakePresidioClient : IPresidioClient
    {
        private readonly Func<string, IReadOnlyList<PresidioEntityMatch>> _analyzer;
        private readonly Func<byte[], string, OcrExtractResult> _ocrExtractor;
        private readonly Func<byte[], string, IReadOnlyList<BoundingBox>, int, byte[]> _applyBoxes;

        public FakePresidioClient(
            Func<string, IReadOnlyList<PresidioEntityMatch>> analyzer,
            Func<byte[], string, OcrExtractResult>? ocrExtractor = null,
            Func<byte[], string, IReadOnlyList<BoundingBox>, int, byte[]>? applyBoxes = null)
        {
            _analyzer = analyzer;
            _ocrExtractor = ocrExtractor ?? ((_, _) => new OcrExtractResult(string.Empty, [], 0, 0));
            _applyBoxes = applyBoxes ?? ((bytes, _, _, _) => bytes);
        }

        public Task<IReadOnlyList<PresidioEntityMatch>> AnalyzeTextAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(_analyzer(text));

        public Task<OcrExtractResult> ExtractOcrAsync(byte[] imageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(_ocrExtractor(imageBytes, fileName));

        public Task<byte[]> ApplyRedactionBoxesAsync(
            byte[] imageBytes,
            string fileName,
            IReadOnlyList<BoundingBox> boxes,
            int padding = 3,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_applyBoxes(imageBytes, fileName, boxes, padding));

        public Task<byte[]> RedactImageAsync(byte[] rawImageBytes, string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(rawImageBytes);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeJiraClient : IJiraClient
    {
        private readonly byte[] _bytes;
        public List<string> DownloadedUrls { get; } = [];

        public FakeJiraClient(byte[] bytes) => _bytes = bytes;

        public Task<IReadOnlyList<JiraIssueModel>> FetchIssuesAsync(string? jqlOverride = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<JiraIssueModel>>([]);

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string contentUrl, CancellationToken cancellationToken = default)
        {
            DownloadedUrls.Add(contentUrl);
            return Task.FromResult(_bytes);
        }

        public Task UpdateIssueDescriptionAsync(string issueKey, string jiraWikiDescription, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task AddCommentAsync(string issueKey, string jiraWikiComment, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeConfluenceClient : IConfluenceClient
    {
        private readonly byte[] _bytes;

        public FakeConfluenceClient(byte[] bytes) => _bytes = bytes;

        public Task<ConfluenceFetchResult> FetchLinkedPagesAsync(IReadOnlyList<JiraIssueModel> jiraIssues, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConfluenceFetchResult());

        public Task<byte[]> DownloadAttachmentToMemoryAsync(string downloadUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(_bytes);
    }
}
