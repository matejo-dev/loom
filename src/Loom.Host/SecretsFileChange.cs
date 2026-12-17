using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Host;

/// <summary>
/// Whether <c>secrets.json</c> changed since the daemon started, and whether the next start would take it. The daemon reads the file once, as it starts, and every source copies its key
/// then: a key renewed while it runs is used only after a restart, which the tray offers. The file is compared byte for
/// byte at each ask, with no watcher, so that Linux behaves as Windows and an editor saving in steps is seen once done.
/// </summary>
public sealed class SecretsFileChange
{
    private readonly string _file;
    private readonly byte[]? _atStart;
    private readonly string _token;
    private readonly PanelSettings _settings;

    /// <param name="file">The daemon's <c>secrets.json</c>.</param>
    /// <param name="atStart">The file's hash as the daemon started, after it wrote its token (<see cref="HashOf"/>).</param>
    /// <param name="token">The local API token in use.</param>
    /// <param name="settings">The settings, which know the configuration the next start would read.</param>
    public SecretsFileChange(string file, byte[]? atStart, string token, PanelSettings settings)
    {
        _file = file;
        _atStart = atStart;
        _token = token;
        _settings = settings;
    }

    /// <summary>The SHA-256 of the file's bytes, or null when there is no file.</summary>
    public static byte[]? HashOf(string file) => Read(file) is { } bytes ? SHA256.HashData(bytes) : null;

    /// <summary>
    /// Null while the file holds the bytes it had as the daemon started (or cannot be read at this moment: asked again at
    /// the next read); else the line for the tray, whether a restart is offered and, when it is not, why.
    /// </summary>
    public SecretsChangeAnswer? Now()
    {
        byte[]? bytes;
        try
        {
            bytes = Read(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var hash = bytes is null ? null : SHA256.HashData(bytes);
        if (hash is null ? _atStart is null : _atStart is not null && hash.AsSpan().SequenceEqual(_atStart))
        {
            return null;
        }

        return Refusal(bytes) is { } reason
            ? new SecretsChangeAnswer(
                "secrets.json changed, but loom would not start with it: it keeps the keys it started with.", false, reason)
            : new SecretsChangeAnswer("secrets.json changed since loom started: Restart loom in this menu puts it in use.", true, null);
    }

    private static byte[]? Read(string file)
    {
        try
        {
            return File.ReadAllBytes(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // What would stop the next start, or make it lose the clients: the token's reader parses the file as JSON with no
    // comment (LocalApiToken), and a start without the token in use writes a new one, which neither the tray nor Claude
    // Code holds; then the configuration's readers that stop the daemon.
    private string? Refusal(byte[]? bytes)
    {
        const string LostToken = "the next start would write a new LocalApiToken, which the tray and Claude Code do not hold; "
            + "put back the LocalApiToken in use.";
        if (bytes is null)
        {
            return $"secrets.json was removed: {LostToken}";
        }

        JsonNode? secrets;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
            secrets = JsonNode.Parse(reader.ReadToEnd());
        }
        catch (JsonException ex)
        {
            return $"secrets.json is not JSON: {ex.Message}";
        }

        if (secrets is not JsonObject json)
        {
            return "secrets.json is not a JSON object.";
        }

        if (json[LocalApiToken.KeyIn(json)] is not JsonValue value
            || !value.TryGetValue<string>(out var token)
            || !string.Equals(token, _token, StringComparison.Ordinal))
        {
            return $"secrets.json does not hold the LocalApiToken in use: {LostToken}";
        }

        return _settings.NextStartRefusalWithSecretsAsSaved();
    }
}

/// <summary>
/// <c>secrets.json</c> changed since the daemon started, as <c>GET /tray/settings/source</c> answers it: the tray's line,
/// whether the next start would take the file (the tray then offers "Restart loom"), and why not when it would not.
/// </summary>
public sealed record SecretsChangeAnswer(string Line, bool Restart, string? Reason);
