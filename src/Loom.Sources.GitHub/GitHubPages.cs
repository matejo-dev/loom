using System.Globalization;

namespace Loom.Sources.GitHub;

/// <summary>
/// The web pages of GitHub, written from names and numbers loom stored, with no call: a
/// pull request's <c>https://github.com/{owner}/{repository}/pull/{number}</c> and an issue's
/// <c>https://github.com/{owner}/{repository}/issues/{number}</c>.
/// </summary>
internal static class GitHubPages
{
    public static string PullRequest(GitHubPullRequestRef pr) => Page(pr, "pull");

    public static string Issue(GitHubPullRequestRef issue) => Page(issue, "issues");

    private static string Page(GitHubPullRequestRef item, string kind) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"https://github.com/{Uri.EscapeDataString(item.Owner)}/{Uri.EscapeDataString(item.Repository)}/{kind}/{item.Number}");
}
