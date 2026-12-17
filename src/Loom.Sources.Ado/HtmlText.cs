using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Loom.Sources.Ado;

/// <summary>
/// The HTML of a work item's description or comment as plain text, with no
/// package: a block element ends a line, a list item, of an ordered list or not, starts with <c>- </c>, <c>&lt;br&gt;</c>
/// breaks the line, every other tag is dropped and keeps its text (a link keeps its text, not its address), entities are
/// decoded after the tags are dropped, so that an escaped <c>&lt;b&gt;</c> stays text. Spaces run together as a browser
/// shows them, each line is trimmed, empty lines are dropped, and the result is trimmed.
/// </summary>
internal static partial class HtmlText
{
    private const char LineEnd = '\n';

    // The elements that start and end a line of their own; any other element flows in its line.
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "dd", "div", "dl", "dt", "figcaption", "figure", "footer", "h1", "h2", "h3",
        "h4", "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "table", "tbody", "td", "tfoot", "th",
        "thead", "tr", "ul",
    };

    // Elements whose content is never text to read.
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "head", "title" };

    /// <summary>The plain text of <paramref name="html"/>.</summary>
    public static string From(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var text = new StringBuilder();
        var hidden = 0;
        var bullet = false;
        var at = 0;
        foreach (Match tag in Tag().Matches(html))
        {
            if (hidden == 0)
            {
                bullet = AppendText(text, html[at..tag.Index], bullet);
            }

            at = tag.Index + tag.Length;
            var name = tag.Groups["name"].Value;
            var closing = tag.Groups["close"].Success;
            if (Hidden.Contains(name))
            {
                hidden = Math.Max(0, hidden + (closing ? -1 : 1));
            }
            else if (string.Equals(name, "br", StringComparison.OrdinalIgnoreCase) || Blocks.Contains(name))
            {
                text.Append(LineEnd);

                // The dash goes before the item's first text, wherever a paragraph inside the item puts it.
                bullet = !closing && (bullet || string.Equals(name, "li", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (hidden == 0)
        {
            AppendText(text, html[at..], bullet);
        }

        return string.Join(LineEnd, text.ToString().Split(LineEnd).Select(l => l.Trim(' ')).Where(l => l.Length > 0));
    }

    // A run of text between tags: its entities decoded, its white space run together into one space, led by the dash of a
    // list item still waiting for its first text. Answers whether the dash is still waiting.
    private static bool AppendText(StringBuilder text, string raw, bool bullet)
    {
        var plain = Space().Replace(WebUtility.HtmlDecode(raw), " ");
        if (bullet && plain.Trim(' ').Length > 0)
        {
            text.Append("- ").Append(plain.TrimStart(' '));
            return false;
        }

        text.Append(plain);
        return bullet;
    }

    [GeneratedRegex(@"<(?<close>/)?(?<name>[A-Za-z][A-Za-z0-9]*)\b[^>]*>|<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    // White space as HTML runs it together, the no-break space (U+00A0) included.
    [GeneratedRegex("[ \\t\\r\\n\\f\\u00A0]+", RegexOptions.CultureInvariant)]
    private static partial Regex Space();
}
