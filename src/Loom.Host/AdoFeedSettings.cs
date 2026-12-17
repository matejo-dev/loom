using Loom.Core.Intake;
using Loom.Sources.Ado;

namespace Loom.Host;

/// <summary>
/// Where the daemon reads Azure DevOps pull request reviews and work items and resolves references, from configuration: the organisation in
/// <c>Sources:Ado:Organization</c> (unset, neither feed nor the work tracker is registered) and the PAT as <c>AdoPat</c>
/// in <c>secrets.json</c> (missing, each feed reports itself not available at every poll and no reference is looked up).
/// </summary>
public static class AdoFeedSettings
{
    /// <summary>The name of the <see cref="HttpClient"/> the feeds read through, from <c>IHttpClientFactory</c>.</summary>
    public const string HttpClientName = "loom-ado";

    /// <summary>
    /// The PR feed and the work item feed, or none when no organisation is configured. Each poll takes a new client of
    /// <see cref="HttpClientName"/> from the factory.
    /// </summary>
    public static IReadOnlyList<ISourceFeed> CreateFeeds(
        IConfiguration configuration, TimeZoneInfo userZone, IHttpClientFactory http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(http);
        return Options(configuration, userZone) is { } options
            ?
            [
                new AdoPullRequestFeed(options, () => http.CreateClient(HttpClientName), time),
                new AdoWorkItemFeed(options, () => http.CreateClient(HttpClientName), time),
            ]
            : [];
    }

    /// <summary>
    /// The work tracker references are resolved through, or null when no
    /// organisation is configured, and then every reference stays unresolved. Same organisation, PAT and client as the
    /// PR feed; without a PAT every lookup answers that it could not ask.
    /// </summary>
    public static AdoWorkTracker? CreateWorkTracker(IConfiguration configuration, IHttpClientFactory http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(http);
        return Options(configuration, TimeZoneInfo.Utc) is { } options
            ? new AdoWorkTracker(options, () => http.CreateClient(HttpClientName), time)
            : null;
    }

    private static AdoPullRequestOptions? Options(IConfiguration configuration, TimeZoneInfo userZone)
    {
        var organization = configuration["Sources:Ado:Organization"];
        if (string.IsNullOrWhiteSpace(organization))
        {
            return null;
        }

        var pat = configuration["AdoPat"];
        return new AdoPullRequestOptions(organization.Trim(), string.IsNullOrWhiteSpace(pat) ? null : pat.Trim(), userZone);
    }
}
