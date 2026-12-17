using Loom.Sources.GitHub;

namespace Loom.Host;

/// <summary>
/// Where the daemon resolves GitHub references and reads GitHub pull
/// request reviews and issues, from configuration: the owners in
/// <c>Sources:GitHub:Organizations</c> (an organisation or a user account each; unset, no GitHub tracker or feed is
/// registered) and each owner's token as <c>GitHubTokens:{owner}</c> in <c>secrets.json</c> (missing, that owner's
/// lookups answer that they could not ask, and its PR and issue feeds report themselves not available at every poll).
/// </summary>
public static class GitHubSettings
{
    /// <summary>The name of the <see cref="HttpClient"/> GitHub is read through, from <c>IHttpClientFactory</c>.</summary>
    public const string HttpClientName = "loom-github";

    /// <summary>One work tracker per configured owner, in the order configured; empty when none is configured.</summary>
    public static IReadOnlyList<GitHubWorkTracker> CreateWorkTrackers(IConfiguration configuration, IHttpClientFactory http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(http);
        return [.. Owners(configuration).Select(owner =>
            new GitHubWorkTracker(new GitHubOptions(owner, Token(configuration, owner)), () => http.CreateClient(HttpClientName), time))];
    }

    /// <summary>
    /// One GitHub PR feed per configured owner, <c>github-prs:{owner}</c>, so that
    /// an owner without a token, or with a refused one, fails alone; empty when no owner is configured.
    /// </summary>
    public static IReadOnlyList<GitHubPullRequestFeed> CreatePullRequestFeeds(
        IConfiguration configuration, TimeZoneInfo userZone, IHttpClientFactory http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(http);
        return [.. Owners(configuration).Select(owner =>
            new GitHubPullRequestFeed(new GitHubOptions(owner, Token(configuration, owner)), userZone, () => http.CreateClient(HttpClientName), time))];
    }

    /// <summary>
    /// One GitHub issue feed per configured owner, <c>github-issues:{owner}</c>,
    /// with the same token as the owner's PR feed, so that an owner without a token, or with a refused one, fails alone;
    /// empty when no owner is configured.
    /// </summary>
    public static IReadOnlyList<GitHubIssueFeed> CreateIssueFeeds(
        IConfiguration configuration, TimeZoneInfo userZone, IHttpClientFactory http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(http);
        return [.. Owners(configuration).Select(owner =>
            new GitHubIssueFeed(new GitHubOptions(owner, Token(configuration, owner)), userZone, () => http.CreateClient(HttpClientName), time))];
    }

    // A list in loom.json ("Organizations": ["a", "b"]); blanks and repeats (ignoring case) dropped.
    private static IEnumerable<string> Owners(IConfiguration configuration) =>
        configuration.GetSection("Sources:GitHub:Organizations").GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static string? Token(IConfiguration configuration, string owner) =>
        configuration["GitHubTokens:" + owner] is { } token && !string.IsNullOrWhiteSpace(token) ? token.Trim() : null;
}
