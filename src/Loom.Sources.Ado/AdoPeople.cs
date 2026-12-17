using System.Text.RegularExpressions;

namespace Loom.Sources.Ado;

/// <summary>
/// The people a PR or a work item knows, and the mentions Azure DevOps stores as <c>@&lt;id&gt;</c> in a comment's text:
/// the Azure DevOps feeds write a mention of a person the item knows with
/// the name, any other as stored. Ids are compared ignoring case, since ADO writes some in upper case.
/// </summary>
internal static partial class AdoPeople
{
    /// <summary>Everyone among <paramref name="people"/> with an id and a name, by id; the first name given for an id wins.</summary>
    public static Dictionary<string, string> Directory(IEnumerable<AdoIdentity> people)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in people)
        {
            if (person.Id.Length > 0 && person.DisplayName.Length > 0)
            {
                known.TryAdd(person.Id, person.DisplayName);
            }
        }

        return known;
    }

    /// <summary><paramref name="text"/> with each stored mention of a person in <paramref name="known"/> written <c>@&lt;name&gt;</c>.</summary>
    public static string Named(string text, Dictionary<string, string> known) =>
        StoredMention().Replace(text, m => known.TryGetValue(m.Groups["id"].Value, out var name) ? "@" + name : m.Value);

    /// <summary>The ids <paramref name="text"/> stores mentions of, as written.</summary>
    public static IEnumerable<string> Mentioned(string text) => StoredMention().Matches(text).Select(m => m.Groups["id"].Value);

    /// <summary>Whether two ADO ids are the same, ignoring case.</summary>
    public static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"@<(?<id>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})>")]
    private static partial Regex StoredMention();
}
