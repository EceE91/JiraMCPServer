using JiraMCPServer.Core.Jira;

namespace JiraMCPServer.Core.Search;

/// <summary>What a sync run did.</summary>
/// <param name="UpdatedSince">The checkpoint used, or null for a full sync.</param>
public sealed record JiraSyncResult(DateTimeOffset? UpdatedSince, int Indexed, IReadOnlyList<string> Deleted);

/// <summary>
/// Keeps the search index in step with Jira: uploads new and changed issues, and removes issues that were
/// deleted in Jira.
/// </summary>
public sealed class JiraIndexSync(JiraApiService jira, JiraSearchIndex index)
{
    /// <summary>Issues are embedded and uploaded this many at a time.</summary>
    public const int DefaultBatchSize = 16;

    /// <summary>
    /// Brings the index up to date.
    /// <list type="number">
    /// <item>Create the index if it does not exist yet.</item>
    /// <item>Read the checkpoint: the newest Updated date already in the index.</item>
    /// <item>Upload every issue changed since then (or all issues when <paramref name="full"/> is true).</item>
    /// <item>Delete documents whose issue no longer exists in Jira.</item>
    /// </list>
    /// </summary>
    /// <param name="full">Ignore the checkpoint and re-index every issue, e.g. after changing the embedding text.</param>
    /// <param name="log">Optional progress messages.</param>
    public async Task<JiraSyncResult> SyncAsync(
        bool full = false,
        int batchSize = DefaultBatchSize,
        Action<string>? log = null,
        CancellationToken ct = default
    )
    {
        await index.EnsureIndexAsync(ct);

        var since = full ? null : await index.GetLastUpdatedAsync(ct);
        log?.Invoke(
            since is null
                ? "Full sync: indexing every issue."
                : $"Incremental sync: issues updated since {since:yyyy-MM-dd HH:mm} (minus one day of safety margin)."
        );

        var indexed = await UploadChangedIssuesAsync(since, Math.Max(1, batchSize), log, ct);

        var deleted = await RemoveDeletedIssuesAsync(ct);
        if (deleted.Count > 0)
            log?.Invoke($"  removed {deleted.Count} deleted issue(s): {string.Join(", ", deleted)}");

        return new JiraSyncResult(since, indexed, deleted);
    }

    /// <summary>
    /// Indexes a single issue right away, e.g. just after it was created, so it is searchable without
    /// waiting for the next sync. Returns false if the issue was not found.
    /// </summary>
    public async Task<bool> IndexIssueAsync(string issueKey, CancellationToken ct = default)
    {
        var issue = await jira.GetIssueForIndexingAsync(issueKey, ct);
        if (issue is null)
            return false;

        await index.UploadAsync([issue], indexedOnCreate: true, ct);
        return true;
    }

    private async Task<int> UploadChangedIssuesAsync(
        DateTimeOffset? since,
        int batchSize,
        Action<string>? log,
        CancellationToken ct
    )
    {
        var total = 0;
        var batch = new List<JiraIssueDocument>(batchSize);

        await foreach (var issue in jira.GetIssuesForIndexingAsync(since, ct))
        {
            batch.Add(issue);
            if (batch.Count == batchSize)
                total += await FlushAsync();
        }
        total += await FlushAsync();
        return total;

        async Task<int> FlushAsync()
        {
            if (batch.Count == 0)
                return 0;

            await index.UploadAsync(batch, ct: ct);
            log?.Invoke($"  uploaded {batch.Count}: {batch[0].Key} .. {batch[^1].Key}");

            var count = batch.Count;
            batch.Clear();
            return count;
        }
    }

    /// <summary>
    /// Jira's search never returns deleted issues, and an incremental sync only sees changed ones, so deletion
    /// candidates are found by comparing all keys in Jira with all keys in the index, then confirmed one by one.
    /// </summary>
    private async Task<IReadOnlyList<string>> RemoveDeletedIssuesAsync(CancellationToken ct)
    {
        var jiraKeys = await jira.GetAllIssueKeysAsync(ct);
        var indexKeys = await index.GetAllKeysAsync(ct);

        // Safety net: an empty answer from Jira (wrong project key, lost permissions) would otherwise wipe the index.
        if (jiraKeys.Count == 0)
            return [];

        // JQL search lags behind new issues, so a ticket created seconds ago (and already indexed on create) can
        // be missing from jiraKeys. Confirm each candidate with the issue endpoint, which is always up to date,
        // before deleting it. There are normally only a few candidates, so the extra calls are cheap.
        var deleted = new List<string>();
        foreach (var key in indexKeys.Where(key => !jiraKeys.Contains(key)).Order())
        {
            if (!await jira.IssueExistsAsync(key, ct))
                deleted.Add(key);
        }

        await index.DeleteAsync(deleted, ct);
        return deleted;
    }
}
