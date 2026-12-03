using Azure;
using Azure.Search.Documents.Indexes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JiraMCPServer.Core.Search;

public static class AzureSearchServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Azure AI Search client and <see cref="JiraSearchIndex"/>. Needs the embedding generator from
    /// <c>AddFoundry</c>, because indexing and searching both embed text.
    /// </summary>
    /// <returns>The names of any required settings that are missing.</returns>
    public static IReadOnlyList<string> AddAzureSearch(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(AzureSearchOptions.SectionName);
        var options = section.Get<AzureSearchOptions>() ?? new AzureSearchOptions();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Endpoint))
            missing.Add("Search__Endpoint");
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            missing.Add("Search__ApiKey");
        if (string.IsNullOrWhiteSpace(options.IndexName))
            missing.Add("Search__IndexName");
        if (missing.Count > 0)
            return missing;

        services.Configure<AzureSearchOptions>(section);

        services.AddSingleton(_ => new SearchIndexClient(
            new Uri(options.Endpoint),
            new AzureKeyCredential(options.ApiKey)
        ));
        services.AddSingleton<JiraSearchIndex>();

        return missing;
    }
}
