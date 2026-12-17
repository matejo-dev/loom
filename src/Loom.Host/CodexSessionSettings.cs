using Loom.Sources.Codex;

namespace Loom.Host;

/// <summary>Where the daemon reads Codex sessions and whether it reads them.</summary>
internal static class CodexSessionSettings
{
    internal const string FoldersKey = "Sources:Codex:SessionsFolders";

    internal const string EnabledKey = "Sources:Codex:Enabled";

    internal static bool Enabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var text = configuration[EnabledKey];
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        return bool.TryParse(text.Trim(), out var enabled)
            ? enabled
            : throw new DaemonConfigurationException(
                $"{EnabledKey} \"{text}\" is not true or false; remove the key to read Codex sessions.");
    }

    internal static string DefaultFolder() => SessionFeedSettings.Trimmed(CodexSessionOptions.DefaultSessionsFolder(
        Environment.GetEnvironmentVariable("CODEX_HOME"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));

    internal static IReadOnlyList<string> ListedFolders(IConfiguration configuration) =>
        SessionFeedSettings.ListedFolders(configuration, FoldersKey);

    internal static IReadOnlyList<CodexSessionOptions> Read(IConfiguration configuration, TimeZoneInfo userZone)
    {
        var listed = ListedFolders(configuration);
        return listed.Count == 0
            ? [new CodexSessionOptions(DefaultFolder(), userZone, IsDefaultFolder: true)]
            : [.. listed.Select(folder => new CodexSessionOptions(folder, userZone))];
    }
}
