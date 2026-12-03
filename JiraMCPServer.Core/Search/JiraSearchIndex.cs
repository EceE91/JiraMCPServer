using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using JiraMCPServer.Core.Jira;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace JiraMCPServer.Core.Search;

/// <summary>A search result: the stored issue plus how well it matched.</summary>
/// <param name="Score">The hybrid (keyword + vector) score. Only useful for comparing results of the same query.</param>
/// <param name="RerankerScore">The semantic ranker's score from 0 to 4. Higher means more relevant; null if the ranker did not run.</param>
public sealed record JiraSearchHit(JiraSearchDocument Document, double? Score, double? RerankerScore);

/// <summary>
/// Owns the Azure AI Search index for Jira issues: creates it, fills it with embedded issues, and runs
/// hybrid searches (keyword + vector, reranked by the semantic ranker).
/// </summary>
public sealed class JiraSearchIndex(
    SearchIndexClient indexClient,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    IOptions<AzureSearchOptions> options
)
{
    private const string HnswConfigurationName = "jira-hnsw";

    /// <summary>
    /// The semantic ranker reorders at most the top 50 results, so we ask the vector query for 50 neighbours
    /// even when we only return a handful. That gives the ranker enough candidates to choose from.
    /// </summary>
    private const int VectorCandidates = 50;

    private readonly SearchClient _searchClient = indexClient.GetSearchClient(options.Value.IndexName);

    public string IndexName => options.Value.IndexName;

    /// <summary>
    /// Creates the index, or updates it if it already exists. Adding fields works on an existing index;
    /// changing a field's type or vector dimensions does not, and needs <see cref="DeleteIndexAsync"/> first.
    /// </summary>
    public async Task EnsureIndexAsync(CancellationToken ct = default)
    {
        // The field list comes straight from the attributes on JiraSearchDocument.
        var fields = new FieldBuilder().Build(typeof(JiraSearchDocument));

        var index = new SearchIndex(IndexName, fields)
        {
            // How vectors are searched. HNSW is an approximate nearest-neighbour graph: fast, and accurate enough.
            // The profile is what the ContentVector field points to (VectorSearchProfileName).
            VectorSearch = new VectorSearch
            {
                Algorithms = { new HnswAlgorithmConfiguration(HnswConfigurationName) },
                Profiles = { new VectorSearchProfile(JiraSearchDocument.VectorProfileName, HnswConfigurationName) },
            },

            // Tells the semantic ranker which fields matter most when it rereads the top results.
            // FieldBuilder keeps the C# property names, so nameof() matches the index field names.
            SemanticSearch = new SemanticSearch
            {
                Configurations =
                {
                    new SemanticConfiguration(
                        JiraSearchDocument.SemanticConfigurationName,
                        new SemanticPrioritizedFields
                        {
                            TitleField = new SemanticField(nameof(JiraSearchDocument.Summary)),
                            ContentFields = { new SemanticField(nameof(JiraSearchDocument.Content)) },
                            KeywordsFields = { new SemanticField(nameof(JiraSearchDocument.Labels)) },
                        }
                    ),
                },
            },
        };

        await indexClient.CreateOrUpdateIndexAsync(index, cancellationToken: ct);
    }

    public async Task DeleteIndexAsync(CancellationToken ct = default) =>
        await indexClient.DeleteIndexAsync(IndexName, ct);

    /// <summary>Number of documents currently in the index.</summary>
    public async Task<long> CountAsync(CancellationToken ct = default) =>
        (await _searchClient.GetDocumentCountAsync(ct)).Value;

    /// <summary>
    /// The newest <see cref="JiraSearchDocument.Updated"/> date among documents uploaded by a sync, or null when
    /// there are none or the index does not exist yet. This is the sync "checkpoint": the index itself remembers
    /// how far we got, so there is no separate state file to lose or keep in step.
    /// </summary>
    /// <remarks>
    /// Documents indexed on create are left out. Otherwise a ticket created today would move the checkpoint to
    /// today, and edits made in Jira since the last real sync would be skipped. "ne true" also matches documents
    /// from before the field existed (null).
    /// </remarks>
    public async Task<DateTimeOffset?> GetLastUpdatedAsync(CancellationToken ct = default)
    {
        var searchOptions = new SearchOptions
        {
            Size = 1,
            Filter = $"{nameof(JiraSearchDocument.IndexedOnCreate)} ne true",
            OrderBy = { $"{nameof(JiraSearchDocument.Updated)} desc" },
        };
        searchOptions.Select.Add(nameof(JiraSearchDocument.Updated));

        try
        {
            var response = await _searchClient.SearchAsync<JiraSearchDocument>("*", searchOptions, ct);
            await foreach (var result in response.Value.GetResultsAsync())
            {
                return result.Document.Updated;
            }
            return null;
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    /// <summary>The keys of all documents in the index.</summary>
    /// <remarks>Paging with Skip works up to 100,000 documents, which is plenty for a single Jira project.</remarks>
    public async Task<HashSet<string>> GetAllKeysAsync(CancellationToken ct = default)
    {
        const int pageSize = 1000;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var searchOptions = new SearchOptions
            {
                Size = pageSize,
                Skip = keys.Count,
                OrderBy = { nameof(JiraSearchDocument.Key) },
            };
            searchOptions.Select.Add(nameof(JiraSearchDocument.Key));

            var response = await _searchClient.SearchAsync<JiraSearchDocument>("*", searchOptions, ct);
            var before = keys.Count;
            await foreach (var result in response.Value.GetResultsAsync())
            {
                keys.Add(result.Document.Key);
            }

            if (keys.Count - before < pageSize)
                return keys;
        }
    }

    /// <summary>Removes documents by issue key. Keys that are not in the index are ignored.</summary>
    public async Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return;
        await _searchClient.DeleteDocumentsAsync(nameof(JiraSearchDocument.Key), keys, cancellationToken: ct);
    }

    /// <summary>
    /// Embeds the issues in one call to the embedding model and uploads them. An issue that is already in the
    /// index (same key) is overwritten, so running this again is safe.
    /// </summary>
    /// <remarks>
    /// The caller decides the batch size. Each issue's text can be up to about 6,000 tokens, so batches of
    /// around 16 issues stay well within the embedding request limits.
    /// </remarks>
    /// <param name="indexedOnCreate">True when called outside a sync run; see <see cref="JiraSearchDocument.IndexedOnCreate"/>.</param>
    public async Task UploadAsync(
        IReadOnlyList<JiraIssueDocument> issues,
        bool indexedOnCreate = false,
        CancellationToken ct = default
    )
    {
        if (issues.Count == 0)
            return;

        var texts = issues.Select(issue => issue.ToEmbeddingText()).ToList();

        // One request for the whole batch; the results come back in the same order as the inputs.
        var vectors = await embeddings.GenerateAsync(texts, cancellationToken: ct);

        var documents = issues.Select(
            (issue, i) => ToSearchDocument(issue, texts[i], vectors[i].Vector.ToArray(), indexedOnCreate)
        );

        var response = await _searchClient.MergeOrUploadDocumentsAsync(documents, cancellationToken: ct);

        // A rejected document does not throw, so check every result.
        var failed = response.Value.Results.Where(r => !r.Succeeded).ToList();
        if (failed.Count > 0)
        {
            var details = string.Join("; ", failed.Select(r => $"{r.Key}: {r.ErrorMessage}"));
            throw new InvalidOperationException($"Failed to index {failed.Count} issue(s): {details}");
        }
    }

    /// <summary>
    /// Hybrid search: the query text goes to keyword (BM25) search and, as an embedding, to vector search.
    /// Azure merges both result lists and the semantic ranker reorders the best ones.
    /// </summary>
    /// <param name="filter">Optional OData filter, e.g. <c>Status eq 'Done'</c>.</param>
    public async Task<IReadOnlyList<JiraSearchHit>> SearchAsync(
        string query,
        int top = 5,
        string? filter = null,
        CancellationToken ct = default
    )
    {
        var vector = await embeddings.GenerateVectorAsync(query, cancellationToken: ct);

        var searchOptions = new SearchOptions
        {
            Size = top,
            Filter = filter,
            QueryType = SearchQueryType.Semantic,
            SemanticSearch = new SemanticSearchOptions
            {
                SemanticConfigurationName = JiraSearchDocument.SemanticConfigurationName,
            },
            VectorSearch = new VectorSearchOptions
            {
                Queries =
                {
                    new VectorizedQuery(vector)
                    {
                        KNearestNeighborsCount = VectorCandidates,
                        Fields = { nameof(JiraSearchDocument.ContentVector) },
                    },
                },
            },
        };

        // Return every field except the vector; nobody needs 1,536 numbers per result.
        foreach (var field in RetrievableFields)
            searchOptions.Select.Add(field);

        var response = await _searchClient.SearchAsync<JiraSearchDocument>(query, searchOptions, ct);

        var hits = new List<JiraSearchHit>();
        await foreach (var result in response.Value.GetResultsAsync())
        {
            hits.Add(new JiraSearchHit(result.Document, result.Score, result.SemanticSearch?.RerankerScore));
        }

        return hits;
    }

    private static readonly string[] RetrievableFields = typeof(JiraSearchDocument)
        .GetProperties()
        .Select(p => p.Name)
        .Where(name => name != nameof(JiraSearchDocument.ContentVector))
        .ToArray();

    private static JiraSearchDocument ToSearchDocument(
        JiraIssueDocument issue,
        string content,
        float[] vector,
        bool indexedOnCreate
    ) =>
        new()
        {
            IndexedOnCreate = indexedOnCreate,
            Key = issue.Key,
            ProjectKey = issue.ProjectKey,
            Url = issue.Url,
            Summary = issue.Summary,
            Content = content,
            IssueType = issue.IssueType,
            Status = issue.Status,
            Resolution = issue.Resolution,
            Priority = issue.Priority,
            Labels = issue.MeaningfulLabels.ToArray(),
            Assignee = issue.Assignee,
            Created = issue.Created,
            Updated = issue.Updated,
            ResolutionDate = issue.ResolutionDate,
            CommentCount = issue.Comments.Count,
            ContentVector = vector,
        };
}
