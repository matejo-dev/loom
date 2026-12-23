using System.Text.RegularExpressions;

namespace Loom.Sources.Slack;

/// <summary>
/// A message's text as loom writes it, from the Slack markup the connector passes on: a mention of a member as
/// <c>@Name</c>, a channel as <c>#name</c>, <c>@here</c>, <c>@channel</c> and <c>@everyone</c> as such, a user group by its
/// handle, a link with a label as <c>label (url)</c> and one without as its URL, Slack's three escapes undone, the invisible
/// marks Slack puts in names left out, and its lines joined with <c> / </c>. Formatting marks (<c>*bold*</c>, <c>_italic_</c>,
/// code) are kept as they are.
/// </summary>
internal static partial class SlackText
{
    /// <summary>The text of a message's lines, a member without a label in the markup named by <paramref name="nameOf"/>.</summary>
    public static string Write(IReadOnlyList<string> lines, Func<string, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var text = Unescape(Markup().Replace(string.Join("\n", lines), m => Token(m.Groups["body"].Value, nameOf)));
        return Visible(text).Trim().ReplaceLineEndings(" / ");
    }

    /// <summary>The member ids the lines mention in person, <c>&lt;@U…&gt;</c>, each once.</summary>
    public static IReadOnlyList<string> Mentioned(IReadOnlyList<string> lines) =>
        [.. lines.SelectMany(line => Markup().Matches(line))
            .Select(m => m.Groups["body"].Value)
            .Where(b => b.StartsWith('@'))
            .Select(b => b[1..].Split('|')[0])
            .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// <paramref name="text"/> without the invisible marks Slack puts in names and text (zero-width space, word joiner,
    /// byte-order mark). The zero-width joiner and non-joiner are kept: emoji and some scripts need them.
    /// </summary>
    public static string Visible(string text) =>
        text.Replace("\u200B", "", StringComparison.Ordinal)
            .Replace("\u2060", "", StringComparison.Ordinal)
            .Replace("\uFEFF", "", StringComparison.Ordinal);

    private static string Token(string body, Func<string, string?> nameOf)
    {
        var bar = body.IndexOf('|', StringComparison.Ordinal);
        var target = bar < 0 ? body : body[..bar];
        var label = bar < 0 ? null : body[(bar + 1)..];
        return target switch
        {
            _ when target.StartsWith('@') => "@" + (label ?? nameOf(target[1..]) ?? SlackPost.UnknownAuthor),
            _ when target.StartsWith('#') => "#" + (label ?? target[1..]),
            "!here" or "!channel" or "!everyone" => "@" + target[1..],
            _ when target.StartsWith("!subteam^", StringComparison.Ordinal) => label ?? "@group",
            _ when target.StartsWith('!') => label ?? "",
            _ when label is null || string.Equals(label, target, StringComparison.Ordinal) => target,
            _ when target.StartsWith("mailto:", StringComparison.Ordinal) => label,
            _ => $"{label} ({target})",
        };
    }

    private static string Unescape(string text) =>
        text.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);

    [GeneratedRegex("<(?<body>[^<>]+)>", RegexOptions.CultureInvariant)]
    private static partial Regex Markup();
}
