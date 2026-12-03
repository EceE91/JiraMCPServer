using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using JiraMCPServer.Core.Jira;
using JiraMCPServer.Core.Rag;
using JiraMCPServer.Core.Search;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace JiraMCPServer;

[McpServerToolType]
public class JiraTools
{
    [
        McpServerTool,
        Description(
            "Lists the work item statuses available in the configured Jira project (e.g. Backlog, In Progress, Done). "
                + "Each status has an ID that other tools require, e.g. when creating a work item."
        )
    ]
    public static async Task<string> GetAllWorkItemStatuses(JiraApiService jiraApiService)
    {
        var statuses = await jiraApiService.GetProjectStatusesAsync();
        return JsonSerializer.Serialize(statuses);
    }

    [
        McpServerTool,
        Description(
            "Retrieves every work item in the configured Jira project, regardless of its status. "
                + "Each item includes its key, summary (title), status name, issue type name and assignee."
        )
    ]
    public static async Task<string> GetAllWorkItems(JiraApiService jiraApiService)
    {
        var workItems = await jiraApiService.GetAllWorkItemsAsync();
        return JsonSerializer.Serialize(workItems);
    }

    [
        McpServerTool,
        Description(
            "Lists the issue types available in the configured Jira project (e.g. Task, Bug, Story). "
                + "Each type has an ID that must be used when creating a work item."
        )
    ]
    public static async Task<string> GetAllWorkItemTypes(JiraApiService jiraApiService)
    {
        var types = await jiraApiService.GetAllWorkItemTypesAsync();
        return JsonSerializer.Serialize(types);
    }

    [
        McpServerTool,
        Description(
            "Creates a new work item (issue) in the configured Jira project with a title, description, issue type, and optional status. "
                + "Call GetAllWorkItemTypes first to look up a valid issue type ID. "
                + "Jira cannot set a status at creation time, so if a status ID is supplied it is applied as a follow-up transition; "
                + "if omitted, the item is moved to Backlog when that transition is available. "
                + "If the knowledge base is configured, the tool first checks for existing issues that describe the same problem. "
                + "When it finds any, nothing is created and the possible duplicates are returned instead: show them to the user, "
                + "and only call this tool again with skipDuplicateCheck=true if the user still wants a new work item."
        )
    ]
    public static async Task<string> CreateWorkItem(
        JiraApiService jiraApiService,
        IServiceProvider services,
        [Description("The title/summary for the work item")] string name,
        [Description("The detailed description for the work item")] string description,
        [Description("The issue type ID for the work item, obtained from the GetAllWorkItemTypes tool")]
            string issueTypeId,
        [Description(
            "Optional status ID to move the work item to after creation, obtained from the GetAllWorkItemStatuses tool. Defaults to Backlog when omitted."
        )]
            string? statusId = null,
        [Description("Set to true to create the work item even though possible duplicates were reported")]
            bool skipDuplicateCheck = false,
        CancellationToken cancellationToken = default
    )
    {
        // The knowledge base is optional: it is only registered when the Foundry and Search settings exist.
        var knowledgeBase = services.GetService<JiraKnowledgeBase>();
        string? duplicateCheckWarning = null;
        if (knowledgeBase is not null && !skipDuplicateCheck)
        {
            IReadOnlyList<JiraSearchHit> duplicates = [];
            try
            {
                // keepUnranked: false, so results the semantic ranker could not score never count as duplicates.
                duplicates = await knowledgeBase.FindSimilarAsync(
                    $"{name}\n\n{description}",
                    top: 3,
                    minScore: JiraKnowledgeBase.DuplicateScore,
                    keepUnranked: false,
                    ct: cancellationToken
                );
            }
            catch (Exception e)
            {
                // The duplicate check is a convenience. If Foundry or Azure AI Search is down, still create the issue.
                duplicateCheckWarning =
                    $"The duplicate check was skipped because the knowledge base is unavailable: {e.Message}";
            }

            if (duplicates.Count > 0)
            {
                return JsonSerializer.Serialize(
                    new
                    {
                        created = false,
                        message = "Possible duplicates found, so no work item was created. Show them to the user; "
                            + "call CreateWorkItem again with skipDuplicateCheck=true if a new work item is still wanted.",
                        possibleDuplicates = duplicates.Select(JiraKnowledgeTools.ToResult),
                    }
                );
            }
        }

        var workItem = await jiraApiService.CreateWorkItemAsync(name, description, issueTypeId, statusId);

        // Without the knowledge base there is nothing to index, so return Jira's response as before.
        var sync = services.GetService<JiraIndexSync>();
        if (sync is null)
        {
            return JsonSerializer.Serialize(workItem);
        }

        // Index the new issue right away, so the next duplicate check or question already finds it.
        // Creating the issue has already succeeded, so a search problem must not turn this into an error.
        var result = JsonNode.Parse(workItem)!.AsObject();
        if (duplicateCheckWarning is not null)
            result["duplicateCheckWarning"] = duplicateCheckWarning;

        var key = result["key"]!.GetValue<string>();
        try
        {
            result["searchIndexed"] = await sync.IndexIssueAsync(key, cancellationToken);
        }
        catch (Exception e)
        {
            result["searchIndexed"] = false;
            result["searchIndexWarning"] =
                $"The work item was created but could not be added to the search index: {e.Message}";
        }

        return result.ToJsonString();
    }
}
