using Azure.Search.Documents.Indexes;

namespace JiraMCPServer.Core.Search;

/// <summary>
/// One Jira issue as stored in the Azure AI Search index. The attributes describe the index schema, so the
/// index can be created straight from this class with <see cref="FieldBuilder"/>.
/// </summary>
/// <remarks>
/// We store one document per issue. Most tickets are short, and the embedding text is capped at about
/// 24,000 characters, so splitting issues into smaller chunks is not needed here. For very long tickets
/// (or Confluence pages) you would split the text and store one document per chunk instead.
/// </remarks>
public sealed class JiraSearchDocument
{
    public const string VectorProfileName = "jira-vector-profile";
    public const string SemanticConfigurationName = "jira-semantic";

    /// <summary>text-embedding-3-small returns 1,536-dimensional vectors. Change this if you use another model.</summary>
    public const int EmbeddingDimensions = 1536;

    /// <summary>The issue key, e.g. "KAN-8". Uploading a document with an existing key overwrites it.</summary>
    [SimpleField(IsKey = true, IsFilterable = true, IsSortable = true)]
    public string Key { get; set; } = "";

    [SimpleField(IsFilterable = true, IsFacetable = true)]
    public string ProjectKey { get; set; } = "";

    [SimpleField]
    public string Url { get; set; } = "";

    [SearchableField(AnalyzerName = "en.microsoft")]
    public string Summary { get; set; } = "";

    /// <summary>The full text that was embedded: metadata header, description and comments.</summary>
    [SearchableField(AnalyzerName = "en.microsoft")]
    public string Content { get; set; } = "";

    [SimpleField(IsFilterable = true, IsFacetable = true)]
    public string? IssueType { get; set; }

    [SimpleField(IsFilterable = true, IsFacetable = true)]
    public string? Status { get; set; }

    [SimpleField(IsFilterable = true, IsFacetable = true)]
    public string? Resolution { get; set; }

    [SimpleField(IsFilterable = true, IsFacetable = true)]
    public string? Priority { get; set; }

    [SearchableField(IsFilterable = true, IsFacetable = true)]
    public string[] Labels { get; set; } = [];

    [SimpleField(IsFilterable = true)]
    public string? Assignee { get; set; }

    [SimpleField(IsFilterable = true, IsSortable = true)]
    public DateTimeOffset Created { get; set; }

    [SimpleField(IsFilterable = true, IsSortable = true)]
    public DateTimeOffset Updated { get; set; }

    [SimpleField(IsFilterable = true, IsSortable = true)]
    public DateTimeOffset? ResolutionDate { get; set; }

    [SimpleField(IsFilterable = true, IsSortable = true)]
    public int CommentCount { get; set; }

    /// <summary>The embedding of <see cref="Content"/>, used for vector (semantic similarity) search.</summary>
    [VectorSearchField(VectorSearchDimensions = EmbeddingDimensions, VectorSearchProfileName = VectorProfileName)]
    public float[]? ContentVector { get; set; }
}
