using System.Globalization;

namespace Loom.Sources.Ado;

/// <summary>
/// The web pages of Azure DevOps, written from names and ids loom stored, with no call:
/// a pull request's <c>https://dev.azure.com/{organisation}/{project}/_git/{repository}/pullrequest/{id}</c> and a work
/// item's <c>https://dev.azure.com/{organisation}/{project}/_workitems/edit/{id}</c>, each name escaped as a path segment.
/// </summary>
internal static class AdoPages
{
    public static string PullRequest(string organization, string project, string repository, int id) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"https://dev.azure.com/{Segment(organization)}/{Segment(project)}/_git/{Segment(repository)}/pullrequest/{id}");

    public static string WorkItem(string organization, string project, int id) =>
        string.Create(CultureInfo.InvariantCulture, $"https://dev.azure.com/{Segment(organization)}/{Segment(project)}/_workitems/edit/{id}");

    private static string Segment(string name) => Uri.EscapeDataString(name);
}
