using System.Text.RegularExpressions;

namespace Loom.Sources.GitHub;

/// <summary>
/// Whether a comment names the user in person: <c>@login</c> with the
/// token user's login, ignoring case as GitHub logins are, and only when no login character or <c>/</c> follows it, so
/// that a team (<c>@org/team</c>) or a longer login is not the user. The login written without <c>@</c> is no mention.
/// </summary>
internal static class GitHubMentions
{
    public static bool Names(string body, string login) =>
        login.Length > 0
        && Regex.IsMatch(
            body,
            "@" + Regex.Escape(login) + "(?![A-Za-z0-9/-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

    /// <summary>
    /// Whether an issue comment names the user in person: as <see cref="Names"/>,
    /// and moreover with no login or address character before the <c>@</c>, so that an address such as
    /// <c>ops@{login}.example.com</c> is not a mention.
    /// </summary>
    /// <remarks>
    /// NOTE: the PR feed keeps <see cref="Names"/>, which still counts an <c>@login</c> with a character before it; the
    /// stricter rule applies to issues only, without changing the PR feed.
    /// </remarks>
    public static bool NamesAsWord(string body, string login) =>
        login.Length > 0
        && Regex.IsMatch(
            body,
            "(?<![A-Za-z0-9._%+-])@" + Regex.Escape(login) + "(?![A-Za-z0-9/-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
}
