using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Core.Storage;
using Loom.Sources.ClaudeCode;
using Loom.Store.Sqlite;

namespace Loom.Host;

/// <summary>Where the daemon reads Claude Code sessions, from configuration, and whether it reads them at all.</summary>
public static class SessionFeedSettings
{
    /// <summary>The switch of the session feeds: <c>true</c> by default.</summary>
    public const string EnabledKey = "Sources:ClaudeCode:Enabled";

    /// <summary>The folders whose sessions loom reads, a list in <c>loom.json</c>.</summary>
    public const string FoldersKey = "Sources:ClaudeCode:ProjectsFolders";

    /// <summary>
    /// The single folder of earlier versions, retired: moved into <see cref="FoldersKey"/> once (<see cref="MoveSingleFolder"/>),
    /// and read as the whole list only while the list is unset and the store is not the source of the settings.
    /// </summary>
    public const string SingleFolderKey = "Sources:ClaudeCode:ProjectsFolder";

    /// <summary>
    /// Whether the daemon reads Claude Code sessions: <see cref="EnabledKey"/>, <c>true</c> or <c>false</c> in any case, by
    /// default <c>true</c>. False registers no session feed and marks their records switched off; turned on again, every feed
    /// starts from its baseline, so that only what is written afterwards is read.
    /// </summary>
    /// <exception cref="DaemonConfigurationException">The key holds something else.</exception>
    public static bool Enabled(IConfiguration configuration)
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
                $"{EnabledKey} \"{text}\" is not true or false; remove the key to read Claude Code sessions.");
    }

    /// <summary>
    /// One feed's options per folder of <see cref="Folders"/>: loom's data folder left out, turns written in the
    /// user's zone. Each feed is named after its folder (<see cref="ClaudeCodeSessionFeed.NameOf"/>).
    /// </summary>
    /// <exception cref="DaemonConfigurationException">A listed folder is not a full path.</exception>
    public static IReadOnlyList<ClaudeCodeSessionOptions> Read(IConfiguration configuration, LoomPaths paths, TimeZoneInfo userZone)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(paths);
        return [.. Folders(configuration).Select(folder => new ClaudeCodeSessionOptions(folder, [paths.DataDir], userZone))];
    }

    /// <summary>
    /// The folders whose sessions loom reads: those listed in <see cref="FoldersKey"/>, blanks dropped, a trailing separator
    /// removed, repeats read once; none listed, <see cref="SingleFolder"/> alone. Only Windows drive paths are compared
    /// ignoring case.
    /// </summary>
    /// <exception cref="DaemonConfigurationException">A listed folder is not a full path.</exception>
    public static IReadOnlyList<string> Folders(IConfiguration configuration)
    {
        var folders = ListedFolders(configuration, FoldersKey, @"; write it whole, such as \\wsl.localhost\Ubuntu\home\<user>\.claude\projects.");
        return folders.Count > 0 ? folders : [SingleFolder(configuration)];
    }

    // The folder-list rules shared by both session settings.
    internal static List<string> ListedFolders(IConfiguration configuration, string key, string invalidPathSuffix = ".")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var drivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = configuration.GetSection(key).GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Trimmed(v!.Trim()))
            .Where(folder => (IsWindowsDrivePath(folder) ? drivePaths : paths).Add(folder))
            .ToList();

        // A relative folder would be read against the daemon's working folder, which the user does not choose.
        if (folders.Find(f => !Path.IsPathFullyQualified(f)) is { } relative)
        {
            throw new DaemonConfigurationException(
                $"{key} \"{relative}\" is not a full path{invalidPathSuffix}");
        }

        return folders;
    }

    private static bool IsWindowsDrivePath(string folder) =>
        OperatingSystem.IsWindows() && folder.Length >= 2 && char.IsAsciiLetter(folder[0]) && folder[1] == Path.VolumeSeparatorChar;

    /// <summary>
    /// The folder an earlier version read: <see cref="SingleFolderKey"/>, else Claude Code's own default
    /// (<see cref="ClaudeCodeSessionOptions.DefaultProjectsFolder"/>). The list's default.
    /// </summary>
    public static string SingleFolder(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var folder = configuration[SingleFolderKey];
        return Trimmed(string.IsNullOrWhiteSpace(folder)
            // CLAUDE_CONFIG_DIR is Claude Code's own variable, read from the environment as Claude Code reads it.
            ? ClaudeCodeSessionOptions.DefaultProjectsFolder(
                Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : folder.Trim());
    }

    /// <summary>
    /// The folder the one session feed of an earlier version read, as it read it: the single folder saved in the store,
    /// else the one <paramref name="configuration"/> gives (<c>loom.json</c> or the environment), else Claude Code's default.
    /// Read at start before <see cref="MoveSingleFolder"/> retires the key.
    /// </summary>
    /// <remarks>
    /// A store that cannot give its settings makes the daemon start from <c>loom.json</c> (<see cref="StoredSettings.Use"/>),
    /// which then gives the folder. NOTE: an earlier version let the environment win over the store; a user who set both is
    /// moved by the store's.
    /// </remarks>
    internal static string FormerFolder(IConfiguration configuration, SettingTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        try
        {
            return SingleOf(table.Read()) is { } saved ? Trimmed(saved) : SingleFolder(configuration);
        }
        catch (Exception ex) when (ex is StoreOpenException or JsonException)
        {
            return SingleFolder(configuration);
        }
    }

    /// <summary>
    /// Once, while the store is the source of the settings: a single folder saved by an earlier version,
    /// in the store or else in <paramref name="file"/>, becomes the list when the list is not saved; and the single folder's
    /// row is deleted. Nothing to do afterwards.
    /// </summary>
    /// <exception cref="StoreOpenException">The store cannot give its settings.</exception>
    internal static void MoveSingleFolder(SettingTable table, JsonObject file, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(file);
        var rows = table.Read();
        var single = SingleOf(rows) ?? (SettingsFile.Get(file, SingleFolderKey) is JsonValue value && value.TryGetValue(out string? text) ? text : null);
        Dictionary<string, string?> changes = new(StringComparer.OrdinalIgnoreCase);
        if (!rows.ContainsKey(FoldersKey) && !string.IsNullOrWhiteSpace(single))
        {
            changes[FoldersKey] = JsonSerializer.Serialize(new[] { single.Trim() });
        }

        if (rows.ContainsKey(SingleFolderKey))
        {
            changes[SingleFolderKey] = null;
        }

        if (changes.Count > 0)
        {
            table.Save(changes, at);
        }
    }

    /// <summary>
    /// Once: the read positions of the one session feed of an earlier version (<see cref="ClaudeCodeSessionFeed.FormerName"/>)
    /// move to the feed of <paramref name="formerFolder"/>, the folder it read, so that none of its sessions is read again:
    /// every session's record, and the feed's own baseline and switched-off mark. The former record
    /// is left emptied under the new feed. Nothing to do once nothing is left under the former name.
    /// </summary>
    internal static void MoveFormerReadPositions(IOwnerStore store, string formerFolder)
    {
        ArgumentNullException.ThrowIfNull(store);
        var former = new Loom.Core.SourceKey(ClaudeCodeSessionFeed.FormerName);
        var feed = ClaudeCodeSessionFeed.NameOf(formerFolder);
        using var tx = store.Begin();
        var moving = tx.Sources.List().Where(r => r.Feed == former).ToList();
        if (moving.Count == 0)
        {
            return;
        }

        foreach (var record in moving)
        {
            if (record.Source != former)
            {
                tx.Sources.Save(record with { Feed = feed });
            }
            else
            {
                if (tx.Sources.Get(feed) is null)
                {
                    tx.Sources.Save(record with { Source = feed, Feed = feed });
                }

                tx.Sources.Save(new SourceRecord(former, feed, null, null, 0, null));
            }
        }

        tx.Commit();
    }

    // The single folder's row: a JSON text, as the tab saved it.
    private static string? SingleOf(IReadOnlyDictionary<string, string> rows) =>
        rows.TryGetValue(SingleFolderKey, out var json) && JsonNode.Parse(json) is JsonValue value
            && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    // "C:\x\" and "C:\x" are one folder; a root such as "C:\" or "/" keeps its separator.
    internal static string Trimmed(string folder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        return trimmed.Length == 0 ? folder : trimmed;
    }
}
