using System.Text.Json;
using JiraMCPServer.Core.Jira;

namespace JiraMCPServer.Ingestion;

/// <summary>One demo ticket from SeedData/jira-seed.json.</summary>
public sealed record SeedIssue(
    string Id,
    string Type,
    string Summary,
    string Description,
    string Status,
    string[] Labels,
    string[] Comments
);

/// <summary>
/// Creates realistic demo tickets (resolved bugs with root causes, open near-duplicates, stories, tasks)
/// so the RAG assistant has something meaningful to search. Every seeded issue gets the label "rag-seed"
/// plus its own seed id (e.g. "seed-07"), so running the command again skips issues that already exist.
/// </summary>
public static class SeedCommand
{
    private const string SeedLabel = "rag-seed";

    public static async Task<int> RunAsync(JiraApiService jira, string seedFile, bool apply)
    {
        var seedIssues = JsonSerializer.Deserialize<List<SeedIssue>>(
            await File.ReadAllTextAsync(seedFile),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
        ) ?? [];

        // Issue type names differ between project templates (e.g. not every project has "Bug"),
        // so map names to ids and fall back to "Task", keeping the original type as a label.
        var issueTypes = (await jira.GetIssueTypesAsync()).Where(t => !t.IsSubtask).ToList();
        var fallbackType = issueTypes.FirstOrDefault(t => t.Name.Equals("Task", StringComparison.OrdinalIgnoreCase))
            ?? issueTypes.First();

        var alreadySeeded = (await jira.GetIssuesWithLabelAsync(SeedLabel))
            .SelectMany(issue => issue.Labels)
            .Where(label => label.StartsWith("seed-"))
            .ToHashSet();

        var toCreate = seedIssues.Where(s => !alreadySeeded.Contains(s.Id)).ToList();
        Console.WriteLine(
            $"{seedIssues.Count} seed issue(s) in {Path.GetFileName(seedFile)}, "
                + $"{seedIssues.Count - toCreate.Count} already in Jira, {toCreate.Count} to create."
        );

        if (!apply)
        {
            foreach (var seed in toCreate)
            {
                var type = ResolveType(seed, issueTypes, fallbackType);
                Console.WriteLine(
                    $"  {seed.Id} [{type.Name} -> {seed.Status}] {seed.Summary} ({seed.Comments.Length} comment(s))"
                );
            }
            Console.WriteLine("Dry run: nothing was created. Run again with --yes to create these issues.");
            return 0;
        }

        var warnings = new List<string>();
        foreach (var seed in toCreate)
        {
            var type = ResolveType(seed, issueTypes, fallbackType);
            var labels = new List<string>(seed.Labels) { SeedLabel, seed.Id };
            if (type != issueTypes.FirstOrDefault(t => t.Name.Equals(seed.Type, StringComparison.OrdinalIgnoreCase)))
            {
                labels.Add(seed.Type.ToLowerInvariant());
            }

            var key = await jira.CreateIssueAsync(seed.Summary, seed.Description, type.Id, labels);

            foreach (var comment in seed.Comments)
            {
                await jira.AddCommentAsync(key, comment);
            }

            // New issues start in the workflow's first status (usually "To Do").
            if (!seed.Status.Equals("To Do", StringComparison.OrdinalIgnoreCase))
            {
                var warning = await jira.TransitionToStatusNameAsync(key, seed.Status);
                if (warning is not null)
                    warnings.Add($"{key}: {warning}");
            }

            Console.WriteLine($"  Created {key} ({seed.Id}) [{type.Name} -> {seed.Status}] {seed.Summary}");
        }

        foreach (var warning in warnings)
        {
            Console.WriteLine($"  Warning: {warning}");
        }
        Console.WriteLine($"Done. Created {toCreate.Count} issue(s).");
        return 0;
    }

    private static JiraIssueType ResolveType(SeedIssue seed, List<JiraIssueType> issueTypes, JiraIssueType fallback) =>
        issueTypes.FirstOrDefault(t => t.Name.Equals(seed.Type, StringComparison.OrdinalIgnoreCase)) ?? fallback;
}
