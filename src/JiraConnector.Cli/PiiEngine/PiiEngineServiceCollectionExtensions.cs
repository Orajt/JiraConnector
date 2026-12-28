using JiraConnector.Cli.Models.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace JiraConnector.Cli.PiiEngine;

public static class PiiEngineServiceCollectionExtensions
{
    public static IServiceCollection AddPiiEngineServices(this IServiceCollection services)
    {
        services.AddSingleton<DeterministicRedactor>();
        services.AddSingleton<AllowlistLoader>();
        services.AddHttpClient<IPresidioClient, PresidioClient>();
        services.AddTransient<IAnonymizerPipeline, AnonymizerPipeline>();
        return services;
    }
}
