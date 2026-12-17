namespace Loom.Testing;

/// <summary>
/// Reads the Outlook link of a meeting to set up: the compose page of Outlook on the web
/// and its parameters, decoded. The tests that pin the encoding itself compare the whole link as a string.
/// </summary>
public static class DraftLinks
{
    /// <summary>Outlook on the web's compose page for a meeting.</summary>
    public const string Compose = "https://outlook.office.com/calendar/0/deeplink/compose";

    /// <summary>
    /// The parameters of <paramref name="url"/> in their order, each decoded once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The link is not the compose page, or names a parameter twice.</exception>
    public static IReadOnlyList<(string Name, string Value)> Parameters(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var at = url.IndexOf('?', StringComparison.Ordinal);
        if (at < 0 || !string.Equals(url[..at], Compose, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"\"{url}\" is not a link to {Compose} with parameters.");
        }

        List<(string Name, string Value)> parameters =
        [
            .. url[(at + 1)..]
                .Split('&')
                .Select(pair => pair.Split('=', 2))
                .Select(pair => (pair[0], Uri.UnescapeDataString(pair.Length > 1 ? pair[1] : string.Empty))),
        ];
        if (parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Count)
        {
            throw new InvalidOperationException($"\"{url}\" names a parameter twice.");
        }

        return parameters;
    }

    /// <summary>The parameters of <paramref name="url"/> by name, decoded, as <see cref="Parameters"/> reads them.</summary>
    public static IReadOnlyDictionary<string, string> Query(string url) =>
        Parameters(url).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
}
