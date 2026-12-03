# Jira MCP Server

A small [Model Context Protocol](https://modelcontextprotocol.io) server, written in .NET 10, that lets AI assistants (GitHub Copilot, JetBrains AI Assistant / Junie, Claude, etc.) read and create work items in a Jira Cloud project.

Note: Atlassian already provides a MCP tool for Jira, this tool is to demonstrate how we can build something similar. Jira is free for up to 10 users, so if you also want to give it a try, sign up directly on the [Atlassian Jira Signup Page](https://www.atlassian.com/try/cloud/signup).

Optionally, it also works as a **RAG-powered Jira assistant**: issues are indexed in Azure AI Search with embeddings from Microsoft Foundry, so the assistant can find similar tickets, answer questions like "how did we fix this before?", and warn about duplicates before creating a new work item. See [Knowledge base (RAG)](#knowledge-base-rag).

## This is a local MCP server

This server runs **on your own machine**. It is not a hosted service and has no URL to connect to.

- It uses the **stdio** transport: your MCP client (Rider, VS Code, Claude Desktop, …) starts the executable as a child process and talks to it over standard input/output.
- The client launches it when needed and stops it when done; you don't run it yourself.
- Your credentials stay in a local `.env` file. Jira data is only sent to your own Jira site and, if you enable the knowledge base, to your own Microsoft Foundry and Azure AI Search resources.

## Tools

| Tool | What it does |
|---|---|
| `get_all_work_items` | Lists every work item in the configured project with its key, summary (title), status, issue type and assignee. Pages through all results. |
| `get_all_work_item_statuses` | Lists the statuses available in the project (e.g. To Do, In Progress, Done) with their IDs. |
| `get_all_work_item_types` | Lists the issue types available in the project (e.g. Task, Bug, Story) with their IDs. |
| `create_work_item` | Creates a work item with a title, description and issue type, then optionally moves it to a given status (defaults to Backlog when available). With the knowledge base enabled, it first checks for duplicates (see below). |
| `search_similar_issues` | *Knowledge base.* Finds issues that mean the same thing as the given text, even with different wording. Returns status, resolution, link and a relevance score (0–4). Optional `onlyResolved` and `excludeTerms`. |
| `ask_jira_knowledge_base` | *Knowledge base.* Answers a question from the indexed issues (descriptions, comments, resolutions) and lists the issues it used as sources. Optional `onlyResolved` and `excludeTerms`. |

All tools work against the single project set in `Jira__DefaultProjectKey`. The two knowledge base tools only appear when the `Foundry__*` and `Search__*` settings are filled in; without them the server starts with the first four tools.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A Jira Cloud site and an [Atlassian API token](https://id.atlassian.com/manage-profile/security/api-tokens)
- For the knowledge base (optional): an Azure subscription with a Microsoft Foundry project and an Azure AI Search service

## Setup

1. Clone the repo and create your `.env` from the example:

   ```bash
   git clone https://github.com/EceE91/JiraMCPServer.git
   cd JiraMCPServer
   cp .env.example .env
   ```

2. Fill in `.env`:

   ```env
   Jira__BaseUrl=https://yourcompany.atlassian.net
   Jira__Email=you@example.com
   Jira__ApiToken=your-api-token-here
   Jira__DefaultProjectKey=ABC

   # Optional: knowledge base (RAG)
   Foundry__Endpoint=https://your-resource.openai.azure.com
   Foundry__ApiKey=your-foundry-key
   Foundry__EmbeddingDeployment=text-embedding-3-small
   Foundry__ChatDeployment=gpt-5-mini
   Search__Endpoint=https://your-search.search.windows.net
   Search__ApiKey=your-search-admin-key
   Search__IndexName=jira-issues
   ```

   `.env` is git-ignored. The server looks for it in the executable's folder and its parent folders, so leaving it in the repo root works. Values can also be passed as environment variables by the MCP client, which take precedence over `.env`.

3. Build:

   ```bash
   dotnet build
   ```

   The executable ends up at `JiraMCPServer/bin/Debug/net10.0/JiraMCPServer.exe` (or `JiraMCPServer.dll` on any OS).

## Connecting a client

Every client needs the same thing: a command that starts the server. Replace the paths below with your own.

### GitHub Copilot in Rider / other JetBrains IDEs

Copilot Chat → **Agent** mode → tools icon → **Add More Tools…**, or edit
`%LOCALAPPDATA%\github-copilot\intellij\mcp.json` directly:

```json
{
  "servers": {
    "jira": {
      "type": "stdio",
      "command": "C:\\path\\to\\JiraMCPServer\\JiraMCPServer\\bin\\Debug\\net10.0\\JiraMCPServer.exe",
      "args": []
    }
  }
}
```

### JetBrains AI Assistant / Junie

**Settings → Tools → AI Assistant → Model Context Protocol (MCP)** (or **Tools → Junie → MCP Settings**) → **Add** → **As JSON**:

```json
{
  "mcpServers": {
    "jira": {
      "command": "C:\\path\\to\\JiraMCPServer\\JiraMCPServer\\bin\\Debug\\net10.0\\JiraMCPServer.exe",
      "args": []
    }
  }
}
```

### Claude Code

```bash
claude mcp add jira -- dotnet /path/to/JiraMCPServer/JiraMCPServer/bin/Debug/net10.0/JiraMCPServer.dll
```

### Testing without an IDE

[MCP Inspector](https://github.com/modelcontextprotocol/inspector) gives you a UI to call each tool directly:

```bash
npx @modelcontextprotocol/inspector dotnet JiraMCPServer/bin/Debug/net10.0/JiraMCPServer.dll
```

## Knowledge base (RAG)

```
Indexing (ingestion app, run when issues change)
  Jira Cloud ──► issue text ──► Foundry embedding model ──► Azure AI Search index

Answering (MCP tools)
  question ──► hybrid search + semantic reranker ──► top issues
           ──► Foundry chat model ──► answer with [KAN-8] citations
```

1. **Ingestion**: the `JiraMCPServer.Ingestion` console app reads every issue with its description, comments, status and resolution. Rich text (Atlassian Document Format) is converted to plain text.
2. **Embedding**: each issue becomes one document. Its text is turned into a vector by the embedding deployment (`text-embedding-3-small`, 1,536 dimensions).
3. **Indexing**: documents go into an Azure AI Search index with a vector field, filterable fields (status, resolution, labels, dates) and a semantic ranker configuration.
4. **Retrieval**: a question runs as a hybrid search (keyword and vector in one request), and the semantic ranker reorders the results and scores them from 0 to 4. Results below 1.5 are dropped, because search always returns *something*, even when nothing is relevant.
5. **Generation**: the chat deployment (`gpt-5-mini`) answers using only the retrieved issues and cites them. If no issue is relevant, the model is not called at all.

**Excluding topics**: search cannot understand "but not X" inside a question. To a vector search, a question that mentions Safari makes Safari tickets *more* similar, not less. So exclusions are passed separately, as `excludeTerms` (MCP tools) or `--exclude` (ingestion app), and become a filter that removes every issue mentioning those words before ranking. The tool descriptions tell the AI client to move "but not about Safari" from the question into `excludeTerms`. When you call the tools by hand, for example in MCP Inspector, fill in `excludeTerms` yourself.

The **duplicate check** in `create_work_item` uses the same search with a stricter score (2.0). If a similar issue exists, nothing is created; the tool returns the possible duplicates and the assistant can ask you before retrying with `skipDuplicateCheck=true`.

### Azure setup

You need two model deployments and a search service, all from the Azure portal:

- **Microsoft Foundry project** with two deployments: an embedding model (`text-embedding-3-small`) to turn text into vectors, and a chat model (`gpt-5-mini`) to write answers. Copy the endpoint and key into `Foundry__*`. The endpoint can be the resource URL; `/openai/v1` is added automatically.
- **Azure AI Search** service. The Free tier is enough for testing. Turn on the **semantic ranker** (Free plan) under *Settings → Semantic ranker*. Copy the URL and an **admin** key (creating the index and uploading need it) into `Search__*`.

The code only depends on the `IEmbeddingGenerator` and `IChatClient` abstractions from Microsoft.Extensions.AI, so switching to another provider only changes `FoundryServiceCollectionExtensions`.

### Ingestion commands

Run them from the repo root after `dotnet build`:

```bash
dotnet JiraMCPServer.Ingestion/bin/Debug/net10.0/JiraMCPServer.Ingestion.dll <command>
```

| Command | What it does |
|---|---|
| `check` | Calls Jira, both Foundry deployments and Azure AI Search once, to catch wrong keys or deployment names early. |
| `preview [--take 5] [--since 2025-01-01]` | Prints the exact text that will be embedded for each issue. Read-only. |
| `seed [--yes]` | Creates 25 realistic demo tickets for a fictional web shop (EcesChocolateShop), with comments and statuses, including a few near-duplicates. Without `--yes` it is a dry run; existing seed tickets are skipped. Use it on a test project. |
| `index [--recreate] [--batch 16]` | Full sync: creates the index if needed, embeds and uploads every issue, and removes issues deleted in Jira. Use `--recreate` after changing the index schema. |
| `sync [--batch 16]` | Incremental sync: only uploads issues changed since the newest one in the index, then removes deleted issues. Cheap to run often. |
| `search "query" [--top 5] [--exclude safari,firefox] [--filter "Status eq 'Done'"]` | Runs a hybrid search and prints the matches with their scores. `--exclude` leaves out issues that mention any of the words. |
| `ask "question" [--resolved] [--exclude safari,firefox]` | Answers a question from the index, like the `ask_jira_knowledge_base` tool. |

A typical first run:

```bash
dotnet JiraMCPServer.Ingestion/bin/Debug/net10.0/JiraMCPServer.Ingestion.dll check
dotnet JiraMCPServer.Ingestion/bin/Debug/net10.0/JiraMCPServer.Ingestion.dll seed --yes
dotnet JiraMCPServer.Ingestion/bin/Debug/net10.0/JiraMCPServer.Ingestion.dll index
dotnet JiraMCPServer.Ingestion/bin/Debug/net10.0/JiraMCPServer.Ingestion.dll ask "How did we fix the checkout timeout with 3-D Secure?"
```

### Keeping the index up to date

The index is a copy of Jira, so it has to be kept in step:

- **Changed issues**: `sync` reads the newest `Updated` date already in the index and asks Jira only for issues updated since then (minus one day, because JQL dates have minute precision and use the Jira user's time zone). The index itself is the checkpoint, so there is no state file to lose.
- **Deleted issues**: Jira's search never returns deleted issues, so `sync` compares all issue keys in Jira with all keys in the index and removes the extras. If Jira returns no keys at all (wrong project, lost permissions), nothing is deleted.
- **New issues from the MCP server**: `create_work_item` indexes the new issue right away, so the next duplicate check or question already finds it. If indexing fails, the issue is still created and the response contains a `searchIndexWarning`.

Issues created or changed directly in Jira are only searchable after the next `sync`. Run it on a schedule (Windows Task Scheduler, cron) or, as a next step, trigger it from Jira webhooks.

## Code style and security checks

**Formatting** uses [CSharpier](https://csharpier.com), installed as a local .NET tool (`dotnet-tools.json`, settings in `.csharpierrc.json`):

```bash
dotnet tool restore
dotnet csharpier check .    # report files that are not formatted
dotnet csharpier format .   # format them
```

Rider and VS Code have CSharpier plugins that format on save.

**Vulnerable packages**: NuGet audit (`Directory.Build.props`) checks every package, including transitive ones, against the GitHub Advisory Database on each restore. High and critical vulnerabilities fail the build. For a full report:

```bash
dotnet list package --vulnerable --include-transitive
```

If a private feed in your global NuGet config breaks that command, add `--source https://api.nuget.org/v3/index.json`.

## Troubleshooting

- **"You must install or update .NET to run this application"**: the client can't find the .NET 10 runtime, usually because it was installed per-user (e.g. by Rider into `%USERPROFILE%\.dotnet`). Either install .NET 10 system-wide, add `"env": { "DOTNET_ROOT": "C:\\Users\\<you>\\.dotnet" }` to the server entry, or use that folder's `dotnet.exe` as the `command` with the `.dll` path in `args`.
- **"Missing configuration: Jira__…"** (in the client's MCP log): `.env` wasn't found or is incomplete.
- **401 / 403 from Jira**: wrong email or API token.
- **404 from Jira**: wrong `Jira__BaseUrl` or `Jira__DefaultProjectKey`.
- **Build fails with "file is locked"**: the MCP client is still running the old server. Stop it in the client, rebuild, then restart it.
- **Don't use `dotnet run` as the command**: build output goes to stdout and corrupts the MCP protocol stream. Point the client at the built `.exe` / `.dll` instead.
- **"Knowledge base tools disabled, missing configuration: …"** (in the client's MCP log): fill in the `Foundry__*` and `Search__*` settings, or ignore it if you only need the Jira tools.
- **`ask` says "I could not find any Jira issues related to this question"**: either nothing relevant is indexed, or the index is out of date. Run `sync`, and try `search` to see the relevance scores.
- **503 "Unable to get service usage to enforce quota" from Azure AI Search**: a temporary problem on the Search service side, seen on the Free tier. Wait a while and run `sync` again; already indexed issues are simply overwritten.
- **"Access is denied" when running a freshly built `.exe`**: some managed Windows machines block new executables. Run the `.dll` with `dotnet` instead.

## Project layout

```
JiraMCPServer/                  # The MCP server (stdio)
├── Program.cs                  # Host setup, .env loading, tool registration
├── JiraTools.cs                # Jira tools, including the duplicate check
├── JiraKnowledgeTools.cs       # search_similar_issues, ask_jira_knowledge_base
└── appsettings.json

JiraMCPServer.Core/             # Shared by the server and the ingestion app
├── Jira/                       # Jira REST API v3 client, ADF conversion, issue documents
├── AI/                         # Foundry models behind Microsoft.Extensions.AI
├── Search/                     # Azure AI Search index schema, indexing and hybrid search
└── Rag/                        # JiraKnowledgeBase: retrieve, augment, generate

JiraMCPServer.Ingestion/        # Console app: check, preview, seed, index, search, ask
└── SeedData/jira-seed.json     # Demo tickets for the seed command
```
