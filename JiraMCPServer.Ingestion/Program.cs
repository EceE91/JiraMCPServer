using JiraMCPServer.Core.Configuration;
using JiraMCPServer.Core.Jira;
using JiraMCPServer.Ingestion;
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

EnvFile.Load();

var builder = Host.CreateApplicationBuilder(args);
// HttpClient logs every request at Information level; keep the console output readable.
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
var missing = builder.Services.AddJiraApi(builder.Configuration);
if (missing.Count > 0)
{
    Console.Error.WriteLine($"Missing configuration: {string.Join(", ", missing)}. Copy .env.example to .env and fill in the values.");
    return 1;
}

using var host = builder.Build();
var jira = host.Services.GetRequiredService<JiraApiService>();

var command = args.FirstOrDefault() ?? "preview";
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

    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Available: preview, seed");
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
