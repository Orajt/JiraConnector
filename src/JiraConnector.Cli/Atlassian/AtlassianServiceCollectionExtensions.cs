using JiraConnector.Cli.Models.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace JiraConnector.Cli.Atlassian;

public static class AtlassianServiceCollectionExtensions
{
    public static IServiceCollection AddAtlassianServices(this IServiceCollection services)
    {
        services.AddSingleton<ConfluenceHtmlConverter>();
        services.AddSingleton<IWikiMarkupConverter, WikiMarkupConverter>();
        services.AddHttpClient<IJiraClient, JiraClient>();
        services.AddHttpClient<IConfluenceClient, ConfluenceClient>();
        return services;
    }
}
