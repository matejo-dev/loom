using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Loom.Store.Sqlite;
using Microsoft.Extensions.Configuration.Json;

namespace Loom.Host;

/// <summary>
/// The settings of the panel's list in loom's store, the source of the daemon's configuration. At start, once the store is open, the daemon imports <c>loom.json</c>'s settings into the store the first
/// time, then reads its user layer from the store: every key of <c>loom.json</c> that is not a setting, as before, and
/// each setting from its row. When the configuration built so fails the checks the daemon stops on, or the store cannot
/// give its settings, the user layer stays <c>loom.json</c> and the daemon says why.
/// </summary>
internal static class StoredSettings
{
    /// <summary>
    /// What a start does with the settings once the store is open, in the one order that is safe: the owner, read before
    /// the settings since they are that owner's rows; the former session feed's read positions, moved before
    /// <see cref="Use"/> retires its folder key, so that a start cut in between can finish on the next one; then
    /// <see cref="Use"/>. The daemon's start and <c>Loom.Host setup</c> both go through here.
    /// </summary>
    public static (Loom.Core.OwnerId Owner, SettingTable Table, SettingsOrigin Origin) Start(
        IConfigurationManager configuration, LoomPaths paths, SqliteStore store, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(store);
        var owner = DaemonSettings.OwnerOf(configuration);
        var table = store.Settings(owner);
        var formerSessionsFolder = SessionFeedSettings.FormerFolder(configuration, table);
        using (var sources = store.ForOwner(owner))
        {
            SessionFeedSettings.MoveFormerReadPositions(sources, formerSessionsFolder);
        }

        return (owner, table, Use(configuration, paths, table, time));
    }

    /// <summary>
    /// Makes the store the source of the settings in <paramref name="configuration"/>, in place of <c>loom.json</c>, which
    /// <see cref="LoomConfiguration.AddUserSources"/> added; or leaves the file there and answers why.
    /// </summary>
    /// <remarks>
    /// <c>loom.json</c> is read again here, as the configuration's JSON reader took it: a file that reader refused has
    /// already stopped the daemon.
    /// </remarks>
    public static SettingsOrigin Use(IConfigurationManager configuration, LoomPaths paths, SettingTable table, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(time);

        var sources = configuration.Sources;
        var at = UserFileIndex(sources, paths);
        var file = sources[at];
        try
        {
            var json = new SettingsFile(paths).Read().Json;
            table.ImportOnce(Of(json), paths.UserSettingsFile, time.GetUtcNow());
            SessionFeedSettings.MoveSingleFolder(table, json, time.GetUtcNow());
            sources[at] = new UserSettingsSource(Over(json, table.Read()));
        }
        catch (Exception ex) when (ex is StoreOpenException or SettingsFileException or JsonException)
        {
            return SettingsOrigin.FromFile($"loom's store could not give the settings: {ex.Message}");
        }

        try
        {
            PanelSettings.StartsWith(configuration, time);
            return SettingsOrigin.FromStore;
        }
        catch (DaemonConfigurationException ex)
        {
            sources[at] = file;
            return SettingsOrigin.FromFile($"loom would not start with the settings in its store: {ex.Message}");
        }
    }

    /// <summary>
    /// The user's settings as the daemon reads them while the store is the source: <paramref name="file"/> without any
    /// setting of the list nor any retired one, then each row of <paramref name="rows"/> that is a setting of the list. A
    /// copy; the file's object is left as it is.
    /// </summary>
    /// <exception cref="JsonException">A row does not hold JSON.</exception>
    public static JsonObject Over(JsonObject file, IReadOnlyDictionary<string, string> rows)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(rows);
        var user = SettingsFile.Parse(file.ToJsonString());
        foreach (var key in PanelSettings.Definitions.Select(d => d.Key).Concat(PanelSettings.RetiredKeys))
        {
            SettingsFile.Set(user, key, null);
        }

        foreach (var definition in PanelSettings.Definitions)
        {
            if (rows.TryGetValue(definition.Key, out var text))
            {
                SettingsFile.Set(user, definition.Key, JsonNode.Parse(text));
            }
        }

        return user;
    }

    /// <summary>The settings of the list that <paramref name="json"/> holds, as JSON text by key: what the store takes from it.</summary>
    public static Dictionary<string, string> Of(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in PanelSettings.Definitions)
        {
            if (SettingsFile.Get(json, definition.Key) is { } value)
            {
                values[definition.Key] = value.ToJsonString();
            }
        }

        return values;
    }

    // Where AddUserSources put loom.json among the configuration's sources.
    private static int UserFileIndex(IList<IConfigurationSource> sources, LoomPaths paths)
    {
        var path = Path.GetFullPath(paths.UserSettingsFile);
        for (var index = 0; index < sources.Count; index++)
        {
            if (sources[index] is JsonConfigurationSource { Path: { } relative, FileProvider: Microsoft.Extensions.FileProviders.PhysicalFileProvider physical }
                && string.Equals(Path.GetFullPath(Path.Combine(physical.Root, relative)), path, StringComparison.Ordinal))
            {
                return index;
            }
        }

        throw new InvalidOperationException($"The daemon's configuration does not read {paths.UserSettingsFile}.");
    }
}

/// <summary>
/// The user layer of the configuration while the store is the source of the settings: the user's
/// settings as one JSON object, read as the configuration reads <c>loom.json</c>, so that a value means the same in both.
/// </summary>
internal sealed class UserSettingsSource(JsonObject settings) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new UserSettingsProvider(settings);
}

/// <summary>The provider of <see cref="UserSettingsSource"/>; the configuration's layers know the user layer by it.</summary>
internal sealed class UserSettingsProvider(JsonObject settings) : ConfigurationProvider
{
    public override void Load()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(settings.ToJsonString()));
        var json = new ConfigurationBuilder().AddJsonStream(stream).Build();
        Data = json.AsEnumerable()
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Where the daemon's settings come from: <see cref="Store"/>, or <see cref="File"/> when the daemon
/// fell back to <c>loom.json</c>, with the reason. Fixed when the daemon starts.
/// </summary>
/// <param name="Source"><c>store</c> or <c>loom.json</c>.</param>
/// <param name="Reason">Why the daemon started from <c>loom.json</c>; null while the store is the source.</param>
public sealed record SettingsOrigin(string Source, string? Reason)
{
    /// <summary>The settings come from loom's store.</summary>
    public const string Store = "store";

    /// <summary>The settings come from <c>loom.json</c>: the fallback.</summary>
    public const string File = "loom.json";

    public static SettingsOrigin FromStore { get; } = new(Store, null);

    [JsonIgnore]
    public bool IsStore => string.Equals(Source, Store, StringComparison.Ordinal);

    /// <summary>The line the panel's Settings heads with on the fallback; null while the store is the source.</summary>
    [JsonIgnore]
    public string? Notice => IsStore ? null : $"Settings from the file: {Reason}";

    /// <summary>The line the tray's tooltip gains on the fallback (at most 127 characters in all); null while the store is the source.</summary>
    [JsonIgnore]
    public string? TrayLine => IsStore ? null : "Settings from loom.json: see Settings in the panel";

    public static SettingsOrigin FromFile(string reason) => new(File, reason);
}
