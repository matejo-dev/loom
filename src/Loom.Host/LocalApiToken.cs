using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Host;

/// <summary>
/// The bearer token that every local client (Claude Code, the tray) presents. Generated at first start
/// and kept in secrets.json, which is made readable by the owner only on Linux at every start.
/// </summary>
public static class LocalApiToken
{
    /// <summary>The token's key in <c>secrets.json</c>, read as configuration by <c>Loom.Host open</c>.</summary>
    public const string Key = "LocalApiToken";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // Configuration and the restart offer use the same case-insensitive key.
    internal static string KeyIn(JsonObject secrets) =>
        secrets.FirstOrDefault(entry => string.Equals(entry.Key, Key, StringComparison.OrdinalIgnoreCase)).Key ?? Key;

    public static string LoadOrCreate(string secretsFile)
    {
        var secrets = new JsonObject();

        if (File.Exists(secretsFile))
        {
            if (!OperatingSystem.IsWindows())
            {
                // UnixCreateMode applies only to new files.
                File.SetUnixFileMode(secretsFile, OwnerOnly);
            }

            secrets = JsonNode.Parse(File.ReadAllText(secretsFile, Encoding.UTF8))?.AsObject() ?? secrets;
        }

        var key = KeyIn(secrets);
        if (secrets[key]?.GetValue<string>() is { Length: > 0 } existing)
        {
            return existing;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        secrets[key] = token;

        Directory.CreateDirectory(Path.GetDirectoryName(secretsFile)!);

        // The mode is set at creation, so the file is never readable by others, not even briefly.
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        using (var stream = new FileStream(secretsFile, options))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(secrets.ToJsonString(Indented));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(secretsFile, OwnerOnly);
        }

        return token;
    }
}
