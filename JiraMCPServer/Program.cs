using JiraMCPServer.Core.Configuration;
using JiraMCPServer.Core.Jira;
using JiraMCPServer.Core.Rag;
using JiraMCPServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Load .env into environment variables before the host reads them (shared with the ingestion app).
// Variables already set in the environment (e.g. by the MCP client) take precedence.
EnvFile.Load();

// Use the build output folder as content root so appsettings.json is found
// even when the MCP client starts the server from another working directory.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// stdout is reserved for the MCP protocol over stdio, so send all logs to stderr.
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

// Registers JiraApiService (shared with the ingestion app) and reports any missing settings.
var missing = builder.Services.AddJiraApi(builder.Configuration);
if (missing.Count > 0)
{
    Console.Error.WriteLine($"Missing configuration: {string.Join(", ", missing)}. Copy .env.example to .env and fill in the values.");
    return 1;
}

// Picks up JiraTools' [McpServerTool] methods and serves them over stdio, the channel
// MCP clients use to talk to this process.
// Note: WithStdioServerTransport() means this server talks to its client over standard input/output rather than over
// a network port (no HTTP, no ModelContextProtocol.AspNetCore involved here).
// That's the standard setup for a local MCP server: the MCP client (e.g. Claude Desktop, Rider, etc.)
// launches JiraMCPServer.exe as a child process on your machine and exchanges JSON-RPC messages over its stdin/stdout.
// It's why Program.cs is careful to route logging to stderr — stdout is reserved entirely for the protocol.
// If you wanted it reachable remotely instead (e.g. other machines/users connecting over HTTP),
// you'd need the ModelContextProtocol.AspNetCore package and something like WithHttpTransport()
// in an ASP.NET Core app instead — but as configured now, it's local-only, one client per process instance.
var mcpServer = builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<JiraTools>();

// The RAG tools (search_similar_issues, ask_jira_knowledge_base) need Microsoft Foundry and Azure AI Search.
// Without those settings the server still starts, with only the plain Jira tools.
var ragMissing = builder.Services.AddJiraKnowledgeBase(builder.Configuration);
if (ragMissing.Count == 0)
{
    mcpServer.WithTools<JiraKnowledgeTools>();
}
else
{
    Console.Error.WriteLine($"Knowledge base tools disabled, missing configuration: {string.Join(", ", ragMissing)}.");
}

var app = builder.Build();
await app.RunAsync();
return 0;
