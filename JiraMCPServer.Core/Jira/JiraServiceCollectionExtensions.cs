using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JiraMCPServer.Core.Jira;

public static class JiraServiceCollectionExtensions
{
    /// <summary>
    /// Binds the "Jira" configuration section and registers <see cref="JiraApiService"/>.
    /// Returns the names of any required settings that are missing, so each app can report them its own way.
    /// </summary>
    public static IReadOnlyList<string> AddJiraApi(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(JiraOptions.SectionName);
        var options = section.Get<JiraOptions>() ?? new JiraOptions();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            missing.Add("Jira__BaseUrl");
        if (string.IsNullOrWhiteSpace(options.Email))
            missing.Add("Jira__Email");
        if (string.IsNullOrWhiteSpace(options.ApiToken))
            missing.Add("Jira__ApiToken");
        if (string.IsNullOrWhiteSpace(options.DefaultProjectKey))
            missing.Add("Jira__DefaultProjectKey");

        services.Configure<JiraOptions>(section);
        services.AddHttpClient();
        services.AddSingleton(sp => new JiraApiService(
            sp.GetRequiredService<IHttpClientFactory>(),
            options.BaseUrl,
            options.Email,
            options.ApiToken,
            options.DefaultProjectKey
        ));

        return missing;
    }
}
