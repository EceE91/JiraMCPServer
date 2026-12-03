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
        JiraSearchIndex index)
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
                    $"Got {vector.Length} dimensions, but the index expects {JiraSearchDocument.EmbeddingDimensions}.");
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
    /// Creates the index if needed, then reads issues from Jira and uploads them in batches.
    /// </summary>
    /// <param name="recreate">Delete the index first. Needed after changing a field's type or the vector size.</param>
    /// <param name="since">Only issues updated since this date; null indexes the whole project.</param>
    public static async Task<int> IndexAsync(
        JiraApiService jira, JiraSearchIndex index, bool recreate, DateTimeOffset? since, int batchSize)
    {
        if (recreate)
        {
            Console.WriteLine($"Deleting index '{index.IndexName}'...");
            try { await index.DeleteIndexAsync(); }
            catch (RequestFailedException e) when (e.Status == 404) { /* nothing to delete */ }
        }

        Console.WriteLine($"Creating or updating index '{index.IndexName}'...");
        await index.EnsureIndexAsync();

        var total = 0;
        var batch = new List<JiraIssueDocument>(batchSize);
        try
        {
            await foreach (var issue in jira.GetIssuesForIndexingAsync(since))
            {
                batch.Add(issue);
                if (batch.Count == batchSize)
                {
                    total += await UploadBatchAsync(index, batch);
                }
            }
            total += await UploadBatchAsync(index, batch);
        }
        catch (RequestFailedException e)
        {
            // The SDK has already retried transient errors (429, 503) a few times before we get here.
            Console.Error.WriteLine($"Azure AI Search rejected the upload ({e.Status}): {e.Message.Split('\n')[0]}");
            Console.Error.WriteLine($"{total} issue(s) were indexed before the error. Running 'index' again is safe.");
            return 1;
        }

        Console.WriteLine(total == 0 ? "No issues to index." : $"Indexed {total} issue(s).");
        return 0;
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
            Console.WriteLine($"   {doc.IssueType} | {doc.Status}{(doc.Resolution is null ? "" : $" ({doc.Resolution})")}" +
                              $" | reranker {hit.RerankerScore:0.00} | score {hit.Score:0.000}");
            Console.WriteLine($"   {doc.Url}");
        }

        return 0;
    }

    /// <summary>Answers a question with the knowledge base and prints the answer and its sources.</summary>
    public static async Task<int> AskAsync(JiraKnowledgeBase knowledgeBase, string question, bool onlyResolved)
    {
        var answer = await knowledgeBase.AskAsync(question, filter: onlyResolved ? JiraKnowledgeBase.ResolvedFilter : null);

        Console.WriteLine(answer.Answer);
        if (answer.Sources.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Sources:");
            foreach (var hit in answer.Sources)
            {
                Console.WriteLine($"  [{hit.Document.Key}] {hit.Document.Summary} (relevance {hit.RerankerScore:0.00}) {hit.Document.Url}");
            }
        }

        return 0;
    }

    private static async Task<int> UploadBatchAsync(JiraSearchIndex index, List<JiraIssueDocument> batch)
    {
        if (batch.Count == 0) return 0;

        await index.UploadAsync(batch);
        Console.WriteLine($"  uploaded {batch.Count}: {batch[0].Key} .. {batch[^1].Key}");

        var count = batch.Count;
        batch.Clear();
        return count;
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
