namespace JiraMCPServer.Core.AI;

/// <summary>
/// Settings for the Microsoft Foundry model deployments, bound from the "Foundry" section
/// (Foundry__Endpoint, Foundry__ApiKey, ... in .env).
/// </summary>
public sealed class FoundryOptions
{
    public const string SectionName = "Foundry";

    /// <summary>
    /// The resource's OpenAI-compatible endpoint, e.g. https://my-resource.openai.azure.com/openai/v1.
    /// A bare resource URL (https://my-resource.openai.azure.com) works too; "/openai/v1" is added automatically.
    /// </summary>
    public string Endpoint { get; set; } = "";

    public string ApiKey { get; set; } = "";

    /// <summary>Deployment name of the embedding model, e.g. text-embedding-3-small.</summary>
    public string EmbeddingDeployment { get; set; } = "text-embedding-3-small";

    /// <summary>Deployment name of the chat model used to generate answers, e.g. gpt-5-mini.</summary>
    public string ChatDeployment { get; set; } = "";
}
