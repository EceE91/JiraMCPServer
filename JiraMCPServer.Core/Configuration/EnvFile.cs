namespace JiraMCPServer.Core.Configuration;

/// <summary>
/// Loads the solution's .env file into environment variables so the .NET configuration system picks the
/// values up (e.g. Jira__BaseUrl maps to the "Jira" section). Shared by the MCP server and the ingestion app.
/// </summary>
public static class EnvFile
{
    /// <summary>
    /// Searches upwards from the executable's folder (bin/... -> solution root), then from the current directory,
    /// so the file is found regardless of where the app is started from. Variables that are already set in the
    /// environment (e.g. by the MCP client) take precedence over the file.
    /// </summary>
    public static void Load(string fileName = ".env")
    {
        var envFile = FindFileUpwards(AppContext.BaseDirectory, fileName)
            ?? FindFileUpwards(Directory.GetCurrentDirectory(), fileName);

        if (envFile is not null)
        {
            DotNetEnv.Env.NoClobber().Load(envFile);
        }
    }

    private static string? FindFileUpwards(string startDirectory, string fileName)
    {
        for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
