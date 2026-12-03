using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JiraMCPServer.Core.Jira;

/// <summary>An issue type available in the project, e.g. ("10001", "Task").</summary>
public sealed record JiraIssueType(string Id, string Name, bool IsSubtask);

/// <summary>
/// Write operations used by the ingestion app's "seed" command to create realistic demo data:
/// issues with labels, comment threads, and a final status.
/// </summary>
public partial class JiraApiService
{
    /// <summary>Lists the issue types of the configured project with their ids.</summary>
    public async Task<IReadOnlyList<JiraIssueType>> GetIssueTypesAsync(CancellationToken cancellationToken = default)
    {
        using var doc = JsonDocument.Parse(await GetAllWorkItemTypesAsync());

        // The createmeta endpoint returns the list as "issueTypes" (older responses use "values").
        var root = doc.RootElement;
        var list =
            root.TryGetProperty("issueTypes", out var issueTypes) ? issueTypes
            : root.TryGetProperty("values", out var values) ? values
            : default;

        if (list.ValueKind != JsonValueKind.Array)
            return [];

        return list.EnumerateArray()
            .Select(t => new JiraIssueType(
                Id: t.GetProperty("id").GetString()!,
                Name: t.GetProperty("name").GetString()!,
                IsSubtask: t.TryGetProperty("subtask", out var subtask) && subtask.GetBoolean()
            ))
            .ToList();
    }

    /// <summary>Returns the keys and labels of all issues in the project that have the given label.</summary>
    public async Task<IReadOnlyList<(string Key, IReadOnlyList<string> Labels)>> GetIssuesWithLabelAsync(
        string label,
        CancellationToken cancellationToken = default
    )
    {
        var httpClient = CreateAuthenticatedClient();
        var jql = Uri.EscapeDataString($"project = {_projectKey} AND labels = \"{label}\"");
        var baseUrl = $"{_baseUrl}/rest/api/3/search/jql?jql={jql}&fields=labels&maxResults=100";

        var result = new List<(string, IReadOnlyList<string>)>();
        string? nextPageToken = null;
        do
        {
            var url = nextPageToken is null
                ? baseUrl
                : $"{baseUrl}&nextPageToken={Uri.EscapeDataString(nextPageToken)}";
            var response = await httpClient.GetAsync(url, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccessWithBody(response, content);

            using var page = JsonDocument.Parse(content);
            foreach (var issue in page.RootElement.GetProperty("issues").EnumerateArray())
            {
                var labels = issue
                    .GetProperty("fields")
                    .GetProperty("labels")
                    .EnumerateArray()
                    .Select(l => l.GetString())
                    .OfType<string>()
                    .ToList();
                result.Add((issue.GetProperty("key").GetString()!, labels));
            }

            var root = page.RootElement;
            var isLast = !root.TryGetProperty("isLast", out var isLastElement) || isLastElement.GetBoolean();
            nextPageToken = !isLast && root.TryGetProperty("nextPageToken", out var token) ? token.GetString() : null;
        } while (nextPageToken is not null);

        return result;
    }

    /// <summary>
    /// Creates an issue with labels via POST /rest/api/3/issue and returns its key. The description is plain
    /// text and is converted to ADF (blank lines become paragraphs, "- " lines become bullet lists).
    /// Unlike <see cref="CreateWorkItemAsync"/>, this does not move the issue to a status afterwards.
    /// </summary>
    public async Task<string> CreateIssueAsync(
        string summary,
        string? description,
        string issueTypeId,
        IEnumerable<string> labels,
        CancellationToken cancellationToken = default
    )
    {
        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = _projectKey },
            ["summary"] = summary,
            ["issuetype"] = new JsonObject { ["id"] = issueTypeId },
            ["labels"] = new JsonArray(labels.Select(l => (JsonNode)l).ToArray()),
        };
        if (!string.IsNullOrWhiteSpace(description))
        {
            fields["description"] = AdfConverter.FromPlainText(description);
        }

        var content = await PostJsonAsync(
            $"{_baseUrl}/rest/api/3/issue",
            new JsonObject { ["fields"] = fields },
            cancellationToken
        );
        using var created = JsonDocument.Parse(content);
        return created.RootElement.GetProperty("key").GetString()!;
    }

    /// <summary>Adds a comment to an issue via POST /rest/api/3/issue/{key}/comment.</summary>
    public async Task AddCommentAsync(string issueKey, string text, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["body"] = AdfConverter.FromPlainText(text) };
        await PostJsonAsync($"{_baseUrl}/rest/api/3/issue/{issueKey}/comment", body, cancellationToken);
    }

    /// <summary>
    /// Moves an issue to the status with the given name (e.g. "Done"), if the workflow allows a direct
    /// transition to it. Returns null on success, or a warning explaining why the issue was not moved.
    /// When an issue reaches a "done" status, Jira sets its resolution automatically in most workflows.
    /// </summary>
    public async Task<string?> TransitionToStatusNameAsync(
        string issueKey,
        string statusName,
        CancellationToken cancellationToken = default
    )
    {
        var httpClient = CreateAuthenticatedClient();
        var transitionsUrl = $"{_baseUrl}/rest/api/3/issue/{issueKey}/transitions";

        var response = await httpClient.GetAsync(transitionsUrl, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessWithBody(response, content);

        using var doc = JsonDocument.Parse(content);
        var transitions = doc.RootElement.GetProperty("transitions").EnumerateArray().ToList();
        var match = transitions.FirstOrDefault(t =>
            string.Equals(
                t.GetProperty("to").GetProperty("name").GetString(),
                statusName,
                StringComparison.OrdinalIgnoreCase
            )
        );

        if (match.ValueKind == JsonValueKind.Undefined)
        {
            var available = string.Join(
                ", ",
                transitions.Select(t => t.GetProperty("to").GetProperty("name").GetString())
            );
            return $"no transition to '{statusName}' (available: {available})";
        }

        var body = new JsonObject { ["transition"] = new JsonObject { ["id"] = match.GetProperty("id").GetString() } };
        await PostJsonAsync(transitionsUrl, body, cancellationToken);
        return null;
    }

    private async Task<string> PostJsonAsync(string url, JsonNode body, CancellationToken cancellationToken)
    {
        var httpClient = CreateAuthenticatedClient();
        var request = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        var response = await httpClient.PostAsync(url, request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessWithBody(response, content);
        return content;
    }
}
