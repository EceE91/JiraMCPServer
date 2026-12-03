namespace JiraMCPServer.Core.Search;

/// <summary>
/// Settings for Azure AI Search, bound from the "Search" section (Search__Endpoint, Search__ApiKey, Search__IndexName).
/// </summary>
public sealed class AzureSearchOptions
{
    public const string SectionName = "Search";

    /// <summary>The service URL, e.g. https://my-search.search.windows.net.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>An admin key. Creating the index and uploading documents need admin rights; querying alone only needs a query key.</summary>
    public string ApiKey { get; set; } = "";

    public string IndexName { get; set; } = "jira-issues";
}
