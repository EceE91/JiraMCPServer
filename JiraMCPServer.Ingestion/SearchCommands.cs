using Azure;
using JiraMCPServer.Core.Jira;
using JiraMCPServer.Core.Rag;
using JiraMCPServer.Core.Search;
using Microsoft.Extensions.AI;

namespace JiraMCPServer.Ingestion;

/// <summary>The commands that talk to Microsoft Foundry and Azure AI Search: check, index and search.</summary>
public static class SearchCommands
{
    /// <summary>
    /// Calls each external service once, so a wrong key or deployment name shows up here and not halfway
    /// through indexing.
    /// </summary>
    public static async Task<int> CheckAsync(
        JiraApiService jira,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        IChatClient chat,
        JiraSearchIndex index
    )
    {
        var ok = true;

        ok &= await RunCheckAsync("Jira", async () =>
        {
            var types = await jira.GetIssueTypesAsync();
            return $"{types.Count} issue type(s) in the project";
        });

        ok &= await RunCheckAsync("Foundry embeddings", async () =>
        {
            var vector = await embeddings.GenerateVectorAsync("Checkout fails with a 500 error");
            return vector.Length == JiraSearchDocument.EmbeddingDimensions
                ? $"{vector.Length} dimensions"
                : throw new InvalidOperationException(
                    $"Got {vector.Length} dimensions, but the index expects {JiraSearchDocument.EmbeddingDimensions}."
                );
        });

        ok &= await RunCheckAsync("Foundry chat", async () =>
        {
            var response = await chat.GetResponseAsync("Reply with the single word OK.");
            return $"replied \"{response.Text.Trim()}\"";
        });

        ok &= await RunCheckAsync("Azure AI Search", async () =>
        {
            try
            {
                return $"index '{index.IndexName}' has {await index.CountAsync()} document(s)";
            }
            catch (RequestFailedException e) when (e.Status == 404)
            {
                return $"connected; index '{index.IndexName}' does not exist yet (run 'index' to create it)";
            }
        });

        return ok ? 0 : 1;
    }

    /// <summary>
    /// Brings the index up to date with Jira: uploads new and changed issues and removes deleted ones.
    /// </summary>
    /// <param name="full">Re-index every issue instead of only those changed since the last sync.</param>
    /// <param name="recreate">Delete the index first. Needed after changing a field's type or the vector size.</param>
    public static async Task<int> SyncAsync(
        JiraIndexSync sync,
        JiraSearchIndex index,
        bool full,
        bool recreate,
        int batchSize
    )
    {
        if (recreate)
        {
            Console.WriteLine($"Deleting index '{index.IndexName}'...");
            try
            {
                await index.DeleteIndexAsync();
            }
            catch (RequestFailedException e) when (e.Status == 404)
            { /* nothing to delete */
            }
        }

        try
        {
            var result = await sync.SyncAsync(full, batchSize, Console.WriteLine);
            // No document count here: Azure AI Search updates it a few seconds after a change, so it would look wrong.
            Console.WriteLine($"Indexed {result.Indexed} issue(s), removed {result.Deleted.Count}.");
            return 0;
        }
        catch (RequestFailedException e)
        {
            // The SDK has already retried transient errors (429, 503) a few times before we get here.
            Console.Error.WriteLine($"Azure AI Search rejected the request ({e.Status}): {e.Message.Split('\n')[0]}");
            Console.Error.WriteLine(
                "Running the command again is safe: already indexed issues are simply overwritten."
            );
            return 1;
        }
    }

    /// <summary>Runs a hybrid search and prints the results with their scores.</summary>
    public static async Task<int> SearchAsync(JiraSearchIndex index, string query, int top, string? filter)
    {
        var hits = await index.SearchAsync(query, top, filter);
        if (hits.Count == 0)
        {
            Console.WriteLine("No results.");
            return 0;
        }

        foreach (var (hit, rank) in hits.Select((h, i) => (h, i + 1)))
        {
            var doc = hit.Document;
            Console.WriteLine($"{rank}. [{doc.Key}] {doc.Summary}");
            Console.WriteLine(
                $"   {doc.IssueType} | {doc.Status}{(doc.Resolution is null ? "" : $" ({doc.Resolution})")}"
                    + $" | reranker {hit.RerankerScore:0.00} | score {hit.Score:0.000}"
            );
            Console.WriteLine($"   {doc.Url}");
        }

        return 0;
    }

    /// <summary>Answers a question with the knowledge base and prints the answer and its sources.</summary>
    public static async Task<int> AskAsync(JiraKnowledgeBase knowledgeBase, string question, bool onlyResolved)
    {
        var answer = await knowledgeBase.AskAsync(
            question,
            filter: onlyResolved ? JiraKnowledgeBase.ResolvedFilter : null
        );

        Console.WriteLine(answer.Answer);
        if (answer.Sources.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Sources:");
            foreach (var hit in answer.Sources)
            {
                Console.WriteLine(
                    $"  [{hit.Document.Key}] {hit.Document.Summary} (relevance {hit.RerankerScore:0.00}) {hit.Document.Url}"
                );
            }
        }

        return 0;
    }

    private static async Task<bool> RunCheckAsync(string name, Func<Task<string>> check)
    {
        try
        {
            Console.WriteLine($"[ OK ] {name}: {await check()}");
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[FAIL] {name}: {e.Message}");
            return false;
        }
    }
}
