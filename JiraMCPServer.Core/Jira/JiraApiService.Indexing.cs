using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace JiraMCPServer.Core.Jira;

/// <summary>
/// The read side used by ingestion: fetches issues with their full history (description, comments,
/// resolution, dates) so they can be embedded and stored in the search index.
/// </summary>
public partial class JiraApiService
{
    private const string IndexingFields =
        "summary,description,issuetype,status,resolution,resolutiondate,priority,labels,"
        + "assignee,reporter,created,updated,comment";

    /// <summary>
    /// Streams every issue in the configured project, oldest update first, via GET /rest/api/3/search/jql.
    /// Pass <paramref name="updatedSince"/> for an incremental sync that only returns issues changed since then.
    /// Results are yielded page by page so the caller can embed and upload while the next page is fetched.
    /// </summary>
    /// <remarks>
    /// JQL date filters only have minute precision and are evaluated in the Jira user's time zone, not UTC.
    /// To avoid missing issues, we go back one extra day. Re-indexing a few unchanged issues is harmless because
    /// documents are uploaded by issue key, so a second upload simply overwrites the first.
    /// </remarks>
    public IAsyncEnumerable<JiraIssueDocument> GetIssuesForIndexingAsync(
        DateTimeOffset? updatedSince = null,
        CancellationToken cancellationToken = default
    )
    {
        var jql = $"project = {_projectKey}";
        if (updatedSince is { } since)
        {
            jql += $" AND updated >= \"{since.AddDays(-1):yyyy-MM-dd HH:mm}\"";
        }
        jql += " ORDER BY updated ASC";

        return SearchIssuesAsync(jql, IndexingFields, pageSize: 100, ToIssueDocumentAsync, cancellationToken);
    }

    /// <summary>Fetches one issue in the same shape as <see cref="GetIssuesForIndexingAsync"/>, or null if it does not exist.</summary>
    /// <remarks>
    /// This uses GET /rest/api/3/issue/{key} and not a JQL search on purpose. Jira's search is eventually
    /// consistent: an issue created a moment ago is often not returned by JQL yet, while the issue endpoint
    /// returns it immediately.
    /// </remarks>
    public async Task<JiraIssueDocument?> GetIssueForIndexingAsync(
        string issueKey,
        CancellationToken cancellationToken = default
    )
    {
        var httpClient = CreateAuthenticatedClient();
        var url = $"{_baseUrl}/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields={IndexingFields}";

        var response = await httpClient.GetAsync(url, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessWithBody(response, content);

        using var issue = JsonDocument.Parse(content);
        return await ToIssueDocumentAsync(httpClient, issue.RootElement, cancellationToken);
    }

    /// <summary>
    /// Checks with GET /rest/api/3/issue/{key} whether an issue still exists in the project. Unlike JQL, this
    /// endpoint sees new issues immediately. An issue that was moved to another project is reported as gone:
    /// Jira then returns it under its new key, which is not the key we asked for.
    /// </summary>
    public async Task<bool> IssueExistsAsync(string issueKey, CancellationToken cancellationToken = default)
    {
        var httpClient = CreateAuthenticatedClient();
        var url = $"{_baseUrl}/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields=summary";

        var response = await httpClient.GetAsync(url, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessWithBody(response, content);

        using var issue = JsonDocument.Parse(content);
        return string.Equals(
            issue.RootElement.GetProperty("key").GetString(),
            issueKey,
            StringComparison.OrdinalIgnoreCase
        );
    }

    /// <summary>
    /// Lists the keys of every issue that currently exists in the project. The search API never returns deleted
    /// issues, so comparing this list with the index is how the sync finds issues to remove.
    /// </summary>
    public async Task<HashSet<string>> GetAllIssueKeysAsync(CancellationToken cancellationToken = default)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jql = $"project = {_projectKey}";

        // Only the key is needed, so ask for a single small field and large pages.
        await foreach (
            var key in SearchIssuesAsync(
                jql,
                "summary",
                pageSize: 1000,
                (_, issue, _) => Task.FromResult(issue.GetProperty("key").GetString()!),
                cancellationToken
            )
        )
        {
            keys.Add(key);
        }
        return keys;
    }

    /// <summary>Runs a JQL search through GET /rest/api/3/search/jql and maps every issue, following nextPageToken.</summary>
    private async IAsyncEnumerable<T> SearchIssuesAsync<T>(
        string jql,
        string fields,
        int pageSize,
        Func<HttpClient, JsonElement, CancellationToken, Task<T>> map,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var httpClient = CreateAuthenticatedClient();

        var baseSearchUrl =
            $"{_baseUrl}/rest/api/3/search/jql?jql={Uri.EscapeDataString(jql)}"
            + $"&fields={fields}&maxResults={pageSize}";

        string? nextPageToken = null;
        do
        {
            var url = nextPageToken is null
                ? baseSearchUrl
                : $"{baseSearchUrl}&nextPageToken={Uri.EscapeDataString(nextPageToken)}";

            var response = await httpClient.GetAsync(url, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccessWithBody(response, content);

            using var page = JsonDocument.Parse(content);
            var root = page.RootElement;

            foreach (var issue in root.GetProperty("issues").EnumerateArray())
            {
                yield return await map(httpClient, issue, cancellationToken);
            }

            var isLast = !root.TryGetProperty("isLast", out var isLastElement) || isLastElement.GetBoolean();
            nextPageToken =
                !isLast && root.TryGetProperty("nextPageToken", out var tokenElement) ? tokenElement.GetString() : null;
        } while (nextPageToken is not null);
    }

    private async Task<JiraIssueDocument> ToIssueDocumentAsync(
        HttpClient httpClient,
        JsonElement issue,
        CancellationToken cancellationToken
    )
    {
        var key = issue.GetProperty("key").GetString()!;
        var fields = issue.GetProperty("fields");

        var labels =
            fields.TryGetProperty("labels", out var labelsElement) && labelsElement.ValueKind == JsonValueKind.Array
                ? labelsElement.EnumerateArray().Select(l => l.GetString()).OfType<string>().ToList()
                : [];

        return new JiraIssueDocument(
            Key: key,
            ProjectKey: _projectKey,
            Url: $"{_baseUrl}/browse/{key}",
            Summary: GetString(fields, "summary") ?? "",
            Description: fields.TryGetProperty("description", out var description)
                ? AdfConverter.ToPlainText(description)
                : null,
            IssueType: GetNestedString(fields, "issuetype", "name"),
            Status: GetNestedString(fields, "status", "name"),
            Resolution: GetNestedString(fields, "resolution", "name"),
            Priority: GetNestedString(fields, "priority", "name"),
            Labels: labels,
            Assignee: GetNestedString(fields, "assignee", "displayName"),
            Reporter: GetNestedString(fields, "reporter", "displayName"),
            Created: ParseJiraDate(GetString(fields, "created")) ?? DateTimeOffset.MinValue,
            Updated: ParseJiraDate(GetString(fields, "updated")) ?? DateTimeOffset.MinValue,
            ResolutionDate: ParseJiraDate(GetString(fields, "resolutiondate")),
            Comments: await GetCommentsAsync(httpClient, key, fields, cancellationToken)
        );
    }

    /// <summary>
    /// The search endpoint only embeds the first page of comments in each issue. When an issue has more
    /// comments than that, fetch them all from GET /rest/api/3/issue/{key}/comment instead.
    /// </summary>
    private async Task<IReadOnlyList<JiraComment>> GetCommentsAsync(
        HttpClient httpClient,
        string issueKey,
        JsonElement fields,
        CancellationToken cancellationToken
    )
    {
        if (!fields.TryGetProperty("comment", out var commentField) || commentField.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var embedded = ParseComments(commentField);
        var total = commentField.TryGetProperty("total", out var totalElement)
            ? totalElement.GetInt32()
            : embedded.Count;
        if (embedded.Count >= total)
        {
            return embedded;
        }

        var comments = new List<JiraComment>(total);
        var startAt = 0;
        while (true)
        {
            var url =
                $"{_baseUrl}/rest/api/3/issue/{issueKey}/comment?startAt={startAt}&maxResults=100&orderBy=created";
            var response = await httpClient.GetAsync(url, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccessWithBody(response, content);

            using var page = JsonDocument.Parse(content);
            var pageComments = ParseComments(page.RootElement);
            comments.AddRange(pageComments);

            startAt += pageComments.Count;
            if (pageComments.Count == 0 || startAt >= page.RootElement.GetProperty("total").GetInt32())
            {
                return comments;
            }
        }
    }

    /// <summary>Reads the "comments" array of a comment page, skipping comments with no text.</summary>
    private static List<JiraComment> ParseComments(JsonElement commentPage)
    {
        if (!commentPage.TryGetProperty("comments", out var comments) || comments.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<JiraComment>();
        foreach (var comment in comments.EnumerateArray())
        {
            var body = comment.TryGetProperty("body", out var bodyElement)
                ? AdfConverter.ToPlainText(bodyElement)
                : null;
            if (string.IsNullOrWhiteSpace(body))
                continue;

            result.Add(
                new JiraComment(
                    Author: GetNestedString(comment, "author", "displayName"),
                    Created: ParseJiraDate(GetString(comment, "created")) ?? DateTimeOffset.MinValue,
                    Body: body
                )
            );
        }
        return result;
    }

    /// <summary>
    /// Jira returns dates like "2024-05-01T13:45:10.123+0200". .NET expects the offset as "+02:00",
    /// so insert the colon before parsing.
    /// </summary>
    internal static DateTimeOffset? ParseJiraDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (value.Length > 5 && value[^5] is '+' or '-' && value[^4..].All(char.IsAsciiDigit))
        {
            value = value.Insert(value.Length - 2, ":");
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }
}
