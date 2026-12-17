using System.Text.RegularExpressions;
using Loom.Core.Application;

namespace Loom.Core.People;

/// <summary>
/// The rules of the user's own list of people: what a person must be to be kept,
/// and what a search finds. A person refused changes nothing, and the reason says why in the user's terms.
/// </summary>
internal static partial class PersonList
{
    public const string NoSuchPerson = "loom has no such person. Nothing was changed.";

    private const string NothingChanged = " Nothing was changed.";

    /// <summary>
    /// <paramref name="person"/> with its outer spaces trimmed, when it may be kept beside <paramref name="people"/>: an alias
    /// of one word, unique among the others ignoring case, a name, and an address with one <c>@</c> and no space.
    /// </summary>
    /// <exception cref="LoomCommandException">Anything else, with the reason.</exception>
    public static Person Checked(Person person, IReadOnlyList<Person> people)
    {
        var alias = person.Alias.Trim();
        var name = person.Name.Trim();
        var address = person.Address.Trim();
        if (alias.Length == 0)
        {
            throw new LoomCommandException("The alias is empty." + NothingChanged);
        }

        if (alias.Any(char.IsWhiteSpace))
        {
            throw new LoomCommandException($"\"{alias}\" is not one word: an alias is the one word you type for the person." + NothingChanged);
        }

        if (name.Length == 0)
        {
            throw new LoomCommandException("The name is empty." + NothingChanged);
        }

        if (!Address().IsMatch(address))
        {
            throw new LoomCommandException($"\"{address}\" is not an e-mail address." + NothingChanged);
        }

        if (people.FirstOrDefault(p => p.Id != person.Id && string.Equals(p.Alias, alias, StringComparison.OrdinalIgnoreCase)) is { } taken)
        {
            throw new LoomCommandException($"{taken.Alias} is already the alias of {taken.Name}." + NothingChanged);
        }

        return person with { Alias = alias, Name = name, Address = address };
    }

    /// <summary>Whether <paramref name="search"/> is in the person's alias, name or address, ignoring case.</summary>
    public static bool Contains(Person person, string search) =>
        person.Alias.Contains(search, StringComparison.OrdinalIgnoreCase)
        || person.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
        || person.Address.Contains(search, StringComparison.OrdinalIgnoreCase);

    // An e-mail address as the user's list keeps it: something, one '@', something, and no space.
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
