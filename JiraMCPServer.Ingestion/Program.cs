using JiraMCPServer.Core.Configuration;
using JiraMCPServer.Core.Jira;
using JiraMCPServer.Core.Rag;
using JiraMCPServer.Core.Search;
using JiraMCPServer.Ingestion;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Loads Jira tickets so they can be searched. Commands:
//
//   preview [--take 5] [--since 2025-01-01]
//     Fetches issues from Jira and prints exactly the text that will later be embedded and stored in
//     Azure AI Search. Read-only, so it is safe to run against any project.
//
//   seed [--yes] [--file path/to/seed.json]
//     Creates realistic demo tickets from SeedData/jira-seed.json in the configured project.
//     Without --yes it only shows what it would create. Already seeded tickets are skipped.
//
//   check
//     Calls Jira, both Foundry deployments and Azure AI Search once, to catch wrong keys early.
//
//   index [--recreate] [--since 2025-01-01] [--batch 16]
//     Creates the search index if needed, then embeds the issues and uploads them. Safe to run again:
//     issues that are already indexed are overwritten.
//
//   search "checkout fails with a 500 error" [--top 5] [--filter "Status eq 'Done'"]
//     Runs a hybrid (keyword + vector) search with semantic reranking and prints the matches.
//
//   ask "how did we fix the 3-D Secure timeout?" [--resolved]
//     Answers a question from the indexed issues (RAG), the same way the ask_jira_knowledge_base MCP tool does.

EnvFile.Load();

var command = args.FirstOrDefault() ?? "preview";

var builder = Host.CreateApplicationBuilder(args);
// HttpClient logs every request at Information level; keep the console output readable.
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Logging.AddFilter("Azure", LogLevel.Warning);

var missing = builder.Services.AddJiraApi(builder.Configuration).ToList();
// preview and seed only need Jira, so Foundry and Search settings are only required for the other commands.
if (command is "check" or "index" or "search" or "ask")
{
    missing.AddRange(builder.Services.AddJiraKnowledgeBase(builder.Configuration));
}
if (missing.Count > 0)
{
    Console.Error.WriteLine($"Missing configuration: {string.Join(", ", missing)}. Copy .env.example to .env and fill in the values.");
    return 1;
}

using var host = builder.Build();
var jira = host.Services.GetRequiredService<JiraApiService>();

switch (command)
{
    case "preview":
        var take = int.TryParse(GetOption(args, "--take"), out var t) ? t : 5;
        var since = DateTimeOffset.TryParse(GetOption(args, "--since"), out var s) ? s : (DateTimeOffset?)null;
        await PreviewAsync(jira, take, since);
        return 0;

    case "seed":
        var seedFile = GetOption(args, "--file") ?? Path.Combine(AppContext.BaseDirectory, "SeedData", "jira-seed.json");
        return await SeedCommand.RunAsync(jira, seedFile, apply: args.Contains("--yes"));

    case "check":
        return await SearchCommands.CheckAsync(
            jira,
            host.Services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
            host.Services.GetRequiredService<IChatClient>(),
            host.Services.GetRequiredService<JiraSearchIndex>());

    case "index":
        return await SearchCommands.IndexAsync(
            jira,
            host.Services.GetRequiredService<JiraSearchIndex>(),
            recreate: args.Contains("--recreate"),
            since: DateTimeOffset.TryParse(GetOption(args, "--since"), out var indexSince) ? indexSince : null,
            batchSize: int.TryParse(GetOption(args, "--batch"), out var b) && b > 0 ? b : 16);

    case "search":
        var query = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
        if (string.IsNullOrWhiteSpace(query))
        {
            Console.Error.WriteLine("Usage: search \"your question\" [--top 5] [--filter \"Status eq 'Done'\"]");
            return 1;
        }
        return await SearchCommands.SearchAsync(
            host.Services.GetRequiredService<JiraSearchIndex>(),
            query,
            top: int.TryParse(GetOption(args, "--top"), out var top) && top > 0 ? top : 5,
            filter: GetOption(args, "--filter"));

    case "ask":
        var question = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
        if (string.IsNullOrWhiteSpace(question))
        {
            Console.Error.WriteLine("Usage: ask \"your question\" [--resolved]");
            return 1;
        }
        return await SearchCommands.AskAsync(
            host.Services.GetRequiredService<JiraKnowledgeBase>(), question, onlyResolved: args.Contains("--resolved"));

    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Available: preview, seed, check, index, search, ask");
        return 1;
}

static async Task PreviewAsync(JiraApiService jira, int take, DateTimeOffset? since)
{
    var count = 0;
    await foreach (var issue in jira.GetIssuesForIndexingAsync(since))
    {
        count++;
        Console.WriteLine(new string('=', 80));
        Console.WriteLine($"{issue.Key} | updated {issue.Updated:yyyy-MM-dd HH:mm} | {issue.Comments.Count} comment(s) | {issue.Url}");
        Console.WriteLine(new string('-', 80));
        Console.WriteLine(issue.ToEmbeddingText());

        if (count >= take) break;
    }

    Console.WriteLine(new string('=', 80));
    Console.WriteLine(count == 0 ? "No issues found." : $"Showed {count} issue(s).");
}

static string? GetOption(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
