using System.Text.RegularExpressions;

namespace Loom.Core.Intake;

/// <summary>
/// The reading of a reference text that every work tracker needs: whether it
/// holds exactly one number, and whether it names a PR without a number. Each tracker builds its own forms on these;
/// the forms themselves are the tracker's.
/// </summary>
public static partial class ReferenceText
{
    /// <summary>True when the text holds exactly one number (one run of digits): <c>PR 123</c>, not <c>PR 123 and PR 124</c>.</summary>
    public static bool HoldsOneNumber(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Number().Count(text) == 1;
    }

    /// <summary>
    /// True when the text names a PR (<c>the PR</c>, <c>this pull request</c>, <c>la PR</c>) and holds no number. The PR
    /// word is a word of its own: <c>PRD</c> or <c>sprint</c> is not one.
    /// </summary>
    public static bool NamesPullRequestWithoutNumber(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Number().Count(text) == 0 && PullRequestWord().IsMatch(text);
    }

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Number();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:pr|pull\s+request)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PullRequestWord();
}
