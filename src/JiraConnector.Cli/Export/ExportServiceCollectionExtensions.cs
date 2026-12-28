using JiraConnector.Cli.Models.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace JiraConnector.Cli.Export;

public static class ExportServiceCollectionExtensions
{
    public static IServiceCollection AddExportServices(this IServiceCollection services)
    {
        services.AddSingleton<IQuarantineService, QuarantineService>();
        services.AddSingleton<IMarkdownExporter, MarkdownExporter>();
        services.AddSingleton<IPlaceholderScanner, PlaceholderScanner>();
        services.AddTransient<IPublishService, PublishService>();
        return services;
    }
}
