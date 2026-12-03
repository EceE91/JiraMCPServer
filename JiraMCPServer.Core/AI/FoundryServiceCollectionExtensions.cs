using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;

namespace JiraMCPServer.Core.AI;

public static class FoundryServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Foundry models behind the provider-neutral Microsoft.Extensions.AI abstractions:
    /// <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/> for embeddings and <see cref="IChatClient"/> for answers.
    /// The rest of the code only depends on those interfaces, so switching to another provider (OpenAI, Ollama, ...)
    /// only changes this method.
    /// </summary>
    /// <remarks>
    /// Foundry exposes an OpenAI-compatible "v1" endpoint, so we use the official OpenAI SDK and point it at
    /// the Foundry resource. Model names in requests are the deployment names you chose in the Foundry portal.
    /// </remarks>
    /// <returns>The names of any required settings that are missing.</returns>
    public static IReadOnlyList<string> AddFoundry(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(FoundryOptions.SectionName);
        var options = section.Get<FoundryOptions>() ?? new FoundryOptions();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Endpoint))
            missing.Add("Foundry__Endpoint");
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            missing.Add("Foundry__ApiKey");
        if (string.IsNullOrWhiteSpace(options.EmbeddingDeployment))
            missing.Add("Foundry__EmbeddingDeployment");
        if (string.IsNullOrWhiteSpace(options.ChatDeployment))
            missing.Add("Foundry__ChatDeployment");
        if (missing.Count > 0)
            return missing;

        services.Configure<FoundryOptions>(section);

        services.AddSingleton(_ => new OpenAIClient(
            new ApiKeyCredential(options.ApiKey),
            new OpenAIClientOptions { Endpoint = ToV1Endpoint(options.Endpoint) }
        ));

        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
            sp.GetRequiredService<OpenAIClient>()
                .GetEmbeddingClient(options.EmbeddingDeployment)
                .AsIEmbeddingGenerator()
        );

        services.AddSingleton<IChatClient>(sp =>
            sp.GetRequiredService<OpenAIClient>().GetChatClient(options.ChatDeployment).AsIChatClient()
        );

        return missing;
    }

    private static Uri ToV1Endpoint(string endpoint)
    {
        var trimmed = endpoint.TrimEnd('/');
        return new Uri(
            trimmed.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + "/openai/v1"
        );
    }
}
