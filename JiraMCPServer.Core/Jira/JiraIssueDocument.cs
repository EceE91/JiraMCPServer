namespace JiraMCPServer.Core.Jira;

/// <summary>
/// Everything we want to know about a Jira issue for search and question answering: the ticket itself,
/// how it was resolved, and the discussion in its comments. Rich text (description, comment bodies) is
/// already converted from Atlassian Document Format to plain text.
/// </summary>
public sealed record JiraIssueDocument(
    string Key,
    string ProjectKey,
    string Url,
    string Summary,
    string? Description,
    string? IssueType,
    string? Status,
    string? Resolution,
    string? Priority,
    IReadOnlyList<string> Labels,
    string? Assignee,
    string? Reporter,
    DateTimeOffset Created,
    DateTimeOffset Updated,
    DateTimeOffset? ResolutionDate,
    IReadOnlyList<JiraComment> Comments
)
{
    /// <summary>
    /// Labels without the ones the seed command adds for its own bookkeeping ("rag-seed", "seed-07", ...).
    /// They say nothing about the problem, so they stay out of the embedding and the index.
    /// </summary>
    public IEnumerable<string> MeaningfulLabels =>
        Labels.Where(label =>
            !label.Equals("rag-seed", StringComparison.OrdinalIgnoreCase)
            && !label.StartsWith("seed-", StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// The text we embed and index for this issue: a header with the most useful metadata, the description,
    /// and the comment thread. Metadata such as status and resolution is included on purpose, because questions
    /// like "how did we fix the login timeout?" depend on it.
    /// </summary>
    /// <param name="maxLength">
    /// Embedding models have an input limit (8,191 tokens for text-embedding-3-small, roughly 4 characters per
    /// token in English). Text beyond this many characters is cut off, dropping the newest comments first.
    /// </param>
    public string ToEmbeddingText(int maxLength = 24_000)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append('[').Append(Key).Append("] ").AppendLine(Summary);

        var labels = MeaningfulLabels.ToList();
        var metadata = new[]
        {
            IssueType is null ? null : $"Type: {IssueType}",
            Status is null ? null : $"Status: {Status}",
            Resolution is null ? null : $"Resolution: {Resolution}",
            Priority is null ? null : $"Priority: {Priority}",
            labels.Count == 0 ? null : $"Labels: {string.Join(", ", labels)}",
        }.OfType<string>();
        builder.AppendLine(string.Join(" | ", metadata));

        if (!string.IsNullOrWhiteSpace(Description))
        {
            builder.AppendLine().AppendLine("Description:").AppendLine(Description);
        }

        if (Comments.Count > 0)
        {
            builder.AppendLine().AppendLine("Comments:");
            foreach (var comment in Comments)
            {
                builder
                    .Append("- ")
                    .Append(comment.Author ?? "Unknown")
                    .Append(" (")
                    .Append(comment.Created.ToString("yyyy-MM-dd"))
                    .Append("): ")
                    .AppendLine(comment.Body);
            }
        }

        var text = builder.ToString().TrimEnd();
        return text.Length <= maxLength ? text : text[..maxLength];
    }
}

/// <summary>A single comment on an issue, with its body converted to plain text.</summary>
public sealed record JiraComment(string? Author, DateTimeOffset Created, string Body);
