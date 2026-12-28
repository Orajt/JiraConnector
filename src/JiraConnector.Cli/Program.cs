using System.CommandLine;
using System.CommandLine.Invocation;
using System.Globalization;
using JiraConnector.Cli.Atlassian;
using JiraConnector.Cli.Export;
using JiraConnector.Cli.Models.Configuration;
using JiraConnector.Cli.Models.Contracts;
using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraConnector.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var configuration = BuildConfiguration();
        var rootCommand = BuildRootCommand(configuration);
        return await rootCommand.InvokeAsync(args).ConfigureAwait(false);
    }

    private static IConfigurationRoot BuildConfiguration()
    {
        return new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddUserSecrets(typeof(Program).Assembly, optional: true)
            .AddEnvironmentVariables(prefix: "JIRACONNECTOR_")
            .Build();
    }

    private static ServiceProvider BuildServiceProvider(IConfiguration configuration, string? allowlistOverride = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddConfiguration(configuration.GetSection("Logging"));
            builder.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss ";
            });
        });

        services.Configure<JiraOptions>(configuration.GetSection("Jira"));
        services.Configure<ConfluenceOptions>(configuration.GetSection("Confluence"));
        services.Configure<PresidioOptions>(configuration.GetSection("Presidio"));
        services.Configure<ExportOptions>(configuration.GetSection("Export"));

        if (!string.IsNullOrWhiteSpace(allowlistOverride))
        {
            services.PostConfigure<PresidioOptions>(opts => opts.AllowlistPath = allowlistOverride);
        }

        services.AddAtlassianServices();
        services.AddPiiEngineServices();
        services.AddExportServices();

        return services.BuildServiceProvider();
    }

    private static RootCommand BuildRootCommand(IConfiguration configuration)
    {
        var root = new RootCommand("Offline Jira & Confluence Refinement Sanitizer (.NET 10 + Presidio)");

        root.AddCommand(BuildFetchCommand(configuration));
        root.AddCommand(BuildApproveCommand(configuration));
        root.AddCommand(BuildPublishCommand(configuration));

        return root;
    }

    private static Command BuildFetchCommand(IConfiguration configuration)
    {
        var jqlOption = new Option<string?>(
            aliases: ["--jql"],
            description: "Override JQL query (default from appsettings.json).");

        var dateOption = new Option<string?>(
            aliases: ["--date"],
            description: "Bundle date in YYYY-MM-DD format (default: today UTC).");

        var outputDirOption = new Option<string?>(
            aliases: ["--output-dir", "--output"],
            description: "Override output root directory.");

        var allowlistOption = new Option<string?>(
            aliases: ["--allowlist"],
            description: "Override path to allowlist.yaml (Layer 3 only).");

        var command = new Command("fetch", "Fetch Jira issues & linked Confluence L1/L2 pages, anonymize, and export Markdown bundle.")
        {
            jqlOption,
            dateOption,
            outputDirOption,
            allowlistOption
        };

        command.SetHandler(async (InvocationContext context) =>
        {
            var ct = context.GetCancellationToken();
            var jqlArg = context.ParseResult.GetValueForOption(jqlOption);
            var dateArg = context.ParseResult.GetValueForOption(dateOption);
            var outputDirArg = context.ParseResult.GetValueForOption(outputDirOption);
            var allowlistArg = context.ParseResult.GetValueForOption(allowlistOption);

            if (!TryParseBundleDate(dateArg, out var bundleDate))
            {
                context.Console.Write($"Invalid --date value '{dateArg}'. Expected YYYY-MM-DD.{Environment.NewLine}");
                context.ExitCode = 2;
                return;
            }

            await using var provider = BuildServiceProvider(configuration, allowlistArg);
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("JiraConnector.Cli.Fetch");

            try
            {
                var jiraOptions = provider.GetRequiredService<IOptions<JiraOptions>>().Value;
                var executedJql = string.IsNullOrWhiteSpace(jqlArg) ? jiraOptions.DefaultJql : jqlArg;

                var jiraClient = provider.GetRequiredService<IJiraClient>();
                var confluenceClient = provider.GetRequiredService<IConfluenceClient>();
                var pipeline = provider.GetRequiredService<IAnonymizerPipeline>();
                var exporter = provider.GetRequiredService<IMarkdownExporter>();

                logger.LogInformation("Fetching Jira issues with configured JQL...");
                var rawIssues = await jiraClient.FetchIssuesAsync(executedJql, ct).ConfigureAwait(false);

                logger.LogInformation("Fetching linked Confluence pages (max depth L2)...");
                var rawConfluence = await confluenceClient.FetchLinkedPagesAsync(rawIssues, ct).ConfigureAwait(false);

                logger.LogInformation("Running 3-layer text anonymization and RAM-only image OCR redaction...");
                var bundle = await pipeline.SanitizeBundleAsync(rawIssues, rawConfluence, executedJql, bundleDate, ct)
                    .ConfigureAwait(false);

                var bundleDir = await exporter.ExportAsync(bundle, outputDirArg, ct).ConfigureAwait(false);
                logger.LogInformation(
                    "Fetch completed. Exported {IssueCount} Jira issue(s), {PageCount} Confluence page(s), {ImageCount} redacted image(s) to {BundleDir}.",
                    bundle.JiraIssues.Count,
                    bundle.Confluence.Pages.Count,
                    bundle.RedactedImages.Count,
                    bundleDir);

                context.ExitCode = 0;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("Fetch operation cancelled.");
                context.ExitCode = 130;
            }
            catch (Exception ex)
            {
                logger.LogError("Fetch failed ({ErrorType}): {Message}", ex.GetType().Name, ex.Message);
                context.ExitCode = 1;
            }
        });

        return command;
    }

    private static Command BuildApproveCommand(IConfiguration configuration)
    {
        var dateOption = new Option<string?>(
            aliases: ["--date"],
            description: "Bundle date in YYYY-MM-DD format (default: today UTC).");

        var outputDirOption = new Option<string?>(
            aliases: ["--output-dir", "--output"],
            description: "Override output root directory.");

        var allOption = new Option<bool>(
            aliases: ["--all"],
            description: "Approve all pending redacted images in _quarantine_images/.");

        var issueOption = new Option<string?>(
            aliases: ["--issue"],
            description: "Approve redacted images for a specific Jira issue key (e.g. PROJ-123).");

        var pageOption = new Option<string?>(
            aliases: ["--page"],
            description: "Approve redacted images for a specific Confluence page folder (e.g. 12345_slug).");

        var fileOption = new Option<string?>(
            aliases: ["--file"],
            description: "Approve a specific relative file path inside _quarantine_images/.");

        var command = new Command("approve", "Move verified redacted images from _quarantine_images/ to ready_for_claude/.../images/.")
        {
            dateOption,
            outputDirOption,
            allOption,
            issueOption,
            pageOption,
            fileOption
        };

        command.SetHandler(async (InvocationContext context) =>
        {
            var ct = context.GetCancellationToken();
            var dateArg = context.ParseResult.GetValueForOption(dateOption);
            var outputDirArg = context.ParseResult.GetValueForOption(outputDirOption);
            var approveAll = context.ParseResult.GetValueForOption(allOption);
            var issueArg = context.ParseResult.GetValueForOption(issueOption);
            var pageArg = context.ParseResult.GetValueForOption(pageOption);
            var fileArg = context.ParseResult.GetValueForOption(fileOption);

            if (!TryParseBundleDate(dateArg, out var bundleDate))
            {
                context.Console.Write($"Invalid --date value '{dateArg}'. Expected YYYY-MM-DD.{Environment.NewLine}");
                context.ExitCode = 2;
                return;
            }

            await using var provider = BuildServiceProvider(configuration);
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("JiraConnector.Cli.Approve");

            try
            {
                var exportOptions = provider.GetRequiredService<IOptions<ExportOptions>>().Value;
                var outputRoot = string.IsNullOrWhiteSpace(outputDirArg)
                    ? exportOptions.OutputRootDirectory
                    : outputDirArg;
                var bundleDir = PathSanitizer.CombineSafe(outputRoot, bundleDate.ToString("yyyy-MM-dd"));

                var quarantineService = provider.GetRequiredService<IQuarantineService>();

                var selector = !string.IsNullOrWhiteSpace(fileArg)
                    ? fileArg
                    : !string.IsNullOrWhiteSpace(issueArg)
                        ? $"Jira/{issueArg.Trim()}"
                        : !string.IsNullOrWhiteSpace(pageArg)
                            ? $"Confluence/{pageArg.Trim()}"
                            : null;

                if (!approveAll && string.IsNullOrWhiteSpace(selector))
                {
                    var pending = quarantineService.ListPendingImages(bundleDir);
                    logger.LogInformation("Found {PendingCount} pending redacted image(s) in quarantine.", pending.Count);
                    foreach (var entry in pending)
                    {
                        context.Console.Write($"  - {entry.SourceCategory}/{entry.SourceFolder}/{entry.FileName}{Environment.NewLine}");
                    }

                    context.Console.Write($"Use --all, --issue <KEY>, --page <ID_Slug>, or --file <relativePath> to approve.{Environment.NewLine}");
                    context.ExitCode = 0;
                    return;
                }

                var approved = await quarantineService.ApproveImagesAsync(bundleDir, approveAll, selector, ct)
                    .ConfigureAwait(false);

                logger.LogInformation("Approved {ApprovedCount} redacted image(s).", approved.Count);
                context.ExitCode = 0;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("Approve operation cancelled.");
                context.ExitCode = 130;
            }
            catch (Exception ex)
            {
                logger.LogError("Approve failed ({ErrorType}): {Message}", ex.GetType().Name, ex.Message);
                context.ExitCode = 1;
            }
        });

        return command;
    }

    private static Command BuildPublishCommand(IConfiguration configuration)
    {
        var inputOption = new Option<string?>(
            aliases: ["--input"],
            description: "Path to a refined Markdown file or directory.");

        var issueOption = new Option<string?>(
            aliases: ["--issue"],
            description: "Publish a specific Jira issue folder inside the bundle.");

        var dryRunOption = new Option<bool>(
            aliases: ["--dry-run"],
            description: "Validate placeholders and preview converted Jira Wiki Markup without calling Jira API.");

        var dateOption = new Option<string?>(
            aliases: ["--date"],
            description: "Bundle date in YYYY-MM-DD format (default: today UTC).");

        var outputDirOption = new Option<string?>(
            aliases: ["--output-dir", "--output"],
            description: "Override output root directory.");

        var asCommentOption = new Option<bool>(
            aliases: ["--as-comment"],
            description: "Publish refined content as a Jira comment instead of overwriting the issue description.");

        var command = new Command("publish", "Scan for unresolved placeholders, convert Markdown to Jira Wiki Markup, and publish to Jira.")
        {
            inputOption,
            issueOption,
            dryRunOption,
            dateOption,
            outputDirOption,
            asCommentOption
        };

        command.SetHandler(async (InvocationContext context) =>
        {
            var ct = context.GetCancellationToken();
            var inputArg = context.ParseResult.GetValueForOption(inputOption);
            var issueArg = context.ParseResult.GetValueForOption(issueOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var dateArg = context.ParseResult.GetValueForOption(dateOption);
            var outputDirArg = context.ParseResult.GetValueForOption(outputDirOption);
            var asComment = context.ParseResult.GetValueForOption(asCommentOption);

            if (!TryParseBundleDate(dateArg, out var bundleDate))
            {
                context.Console.Write($"Invalid --date value '{dateArg}'. Expected YYYY-MM-DD.{Environment.NewLine}");
                context.ExitCode = 2;
                return;
            }

            await using var provider = BuildServiceProvider(configuration);
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("JiraConnector.Cli.Publish");

            try
            {
                var exportOptions = provider.GetRequiredService<IOptions<ExportOptions>>().Value;
                var outputRoot = string.IsNullOrWhiteSpace(outputDirArg)
                    ? exportOptions.OutputRootDirectory
                    : outputDirArg;
                var bundleDir = PathSanitizer.CombineSafe(outputRoot, bundleDate.ToString("yyyy-MM-dd"));

                string targetInput;
                if (!string.IsNullOrWhiteSpace(inputArg))
                {
                    targetInput = inputArg;
                }
                else if (!string.IsNullOrWhiteSpace(issueArg))
                {
                    var safeKey = PathSanitizer.SanitizeSegment(issueArg, "ISSUE");
                    targetInput = PathSanitizer.CombineSafe(bundleDir, QuarantineService.ReadyFolderName, "Jira", safeKey);
                }
                else
                {
                    targetInput = PathSanitizer.CombineSafe(bundleDir, QuarantineService.ReadyFolderName, "Jira");
                }

                var publishService = provider.GetRequiredService<IPublishService>();
                var results = await publishService.PublishAsync(targetInput, bundleDir, dryRun, asComment, ct)
                    .ConfigureAwait(false);

                if (results.Count == 0)
                {
                    logger.LogInformation("No Markdown files found to publish.");
                    context.ExitCode = 0;
                    return;
                }

                var anyFailed = false;
                foreach (var result in results)
                {
                    if (!result.Succeeded)
                    {
                        anyFailed = true;
                        context.Console.Write($"[BLOCKED] {result.JiraKey} ({Path.GetFileName(result.SourceFilePath)}): {result.ErrorMessage}{Environment.NewLine}");
                        foreach (var violation in result.Violations)
                        {
                            context.Console.Write($"  Line {violation.LineNumber}: {violation.PlaceholderToken}{Environment.NewLine}");
                        }
                    }
                    else if (result.IsDryRun)
                    {
                        context.Console.Write($"[DRY-RUN] {result.JiraKey} ({Path.GetFileName(result.SourceFilePath)}):{Environment.NewLine}");
                        context.Console.Write($"{result.ConvertedWikiMarkup}{Environment.NewLine}");
                        context.Console.Write($"---{Environment.NewLine}");
                    }
                    else
                    {
                        context.Console.Write($"[PUBLISHED] {result.JiraKey} -> archived to {result.ArchivedPath}{Environment.NewLine}");
                    }
                }

                context.ExitCode = anyFailed ? 1 : 0;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("Publish operation cancelled.");
                context.ExitCode = 130;
            }
            catch (Exception ex)
            {
                logger.LogError("Publish failed ({ErrorType}): {Message}", ex.GetType().Name, ex.Message);
                context.ExitCode = 1;
            }
        });

        return command;
    }

    private static bool TryParseBundleDate(string? rawDate, out DateOnly date)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
        {
            date = DateOnly.FromDateTime(DateTime.UtcNow);
            return true;
        }

        return DateOnly.TryParseExact(rawDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
