using System.ComponentModel;
using System.Text.Json;
using JiraMCPServer.Core.Rag;
using JiraMCPServer.Core.Search;
using ModelContextProtocol.Server;

namespace JiraMCPServer;

/// <summary>
/// MCP tools backed by the Azure AI Search index. They are only registered when the Foundry and Search
/// settings are present (see Program.cs).
/// </summary>
[McpServerToolType]
public class JiraKnowledgeTools
{
    [
        McpServerTool(Name = "search_similar_issues"),
        Description(
            "Finds existing Jira issues that are similar in meaning to the given text, even when they use different words. "
                + "Use it to find related or duplicate tickets, or earlier occurrences of a problem. "
                + "Returns the matching issues with their status, resolution, link and a relevance score from 0 to 4."
        )
    ]
    public static async Task<string> SearchSimilarIssues(
        JiraKnowledgeBase knowledgeBase,
        [Description("A problem description, error message or ticket text to compare against")] string text,
        [Description("Maximum number of issues to return (1-20)")] int top = 5,
        [Description("Only return issues that were resolved")] bool onlyResolved = false,
        CancellationToken cancellationToken = default
    )
    {
        var hits = await knowledgeBase.FindSimilarAsync(
            text,
            Math.Clamp(top, 1, 20),
            filter: onlyResolved ? JiraKnowledgeBase.ResolvedFilter : null,
            ct: cancellationToken
        );

        return JsonSerializer.Serialize(hits.Select(ToResult));
    }

    [
        McpServerTool(Name = "ask_jira_knowledge_base"),
        Description(
            "Answers a question using the team's Jira history: descriptions, comments and how issues were resolved. "
                + "Use it for questions like 'how did we fix X before?' or 'have we seen this error?'. "
                + "The answer cites the Jira issues it is based on and lists them as sources."
        )
    ]
    public static async Task<string> AskJiraKnowledgeBase(
        JiraKnowledgeBase knowledgeBase,
        [Description("The question to answer")] string question,
        [Description("Only use issues that were resolved")] bool onlyResolved = false,
        CancellationToken cancellationToken = default
    )
    {
        var answer = await knowledgeBase.AskAsync(
            question,
            filter: onlyResolved ? JiraKnowledgeBase.ResolvedFilter : null,
            ct: cancellationToken
        );

        return JsonSerializer.Serialize(new { answer = answer.Answer, sources = answer.Sources.Select(ToResult) });
    }

    internal static object ToResult(JiraSearchHit hit) =>
        new
        {
            key = hit.Document.Key,
            summary = hit.Document.Summary,
            status = hit.Document.Status,
            resolution = hit.Document.Resolution,
            url = hit.Document.Url,
            relevance = hit.RerankerScore is { } score ? Math.Round(score, 2) : (double?)null,
        };
}
