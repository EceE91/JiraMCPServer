using JiraMCPServer.Core.AI;
using JiraMCPServer.Core.Search;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JiraMCPServer.Core.Rag;

public static class RagServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the knowledge base needs: the Foundry models, the Azure AI Search index and
    /// <see cref="JiraKnowledgeBase"/> itself. Nothing is registered for the knowledge base if a setting is missing.
    /// </summary>
    /// <returns>The names of any required settings that are missing.</returns>
    public static IReadOnlyList<string> AddJiraKnowledgeBase(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        var missing = new List<string>();
        missing.AddRange(services.AddFoundry(configuration));
        missing.AddRange(services.AddAzureSearch(configuration));
        if (missing.Count > 0)
            return missing;

        services.AddSingleton<JiraKnowledgeBase>();
        services.AddSingleton<JiraIndexSync>();
        return missing;
    }
}
