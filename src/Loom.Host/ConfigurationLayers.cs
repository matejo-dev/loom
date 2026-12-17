using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.FileProviders;

namespace Loom.Host;

/// <summary>
/// The daemon's configuration seen around the user's layer: the
/// user's settings, from loom's store over the keys of <c>loom.json</c> that are not settings, or <c>loom.json</c> itself
/// on the fallback; the layers read before it (the shipped <c>appsettings.json</c>, the command line, unprefixed
/// environment variables), which it overrides, and those read after it (<c>secrets.json</c>, the <c>LOOM_</c> variables),
/// which override it. The configuration is read once, when the daemon starts, so it is the configuration in use.
/// </summary>
internal sealed class ConfigurationLayers
{
    private readonly IReadOnlyList<IConfigurationProvider> _providers;
    private readonly int _userFile;
    private readonly int _secretsFile;
    private readonly string _secretsPath;

    public ConfigurationLayers(IConfiguration configuration, LoomPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _providers = configuration is IConfigurationRoot root
            ? [.. root.Providers]
            : throw new InvalidOperationException("The daemon's configuration does not list its layers.");
        var userFile = Path.GetFullPath(paths.UserSettingsFile);
        _userFile = _providers
            .Select((provider, index) => (provider, index))
            .LastOrDefault(p => p.provider is UserSettingsProvider || IsFile(p.provider, userFile), (null!, -1)).index;
        if (_userFile < 0)
        {
            throw new InvalidOperationException($"The daemon's configuration does not read {paths.UserSettingsFile}.");
        }

        _secretsPath = Path.GetFullPath(paths.SecretsFile);
        _secretsFile = _providers
            .Select((provider, index) => (provider, index))
            .LastOrDefault(p => IsFile(p.provider, _secretsPath), (null!, -1)).index;
        if (_secretsFile < 0)
        {
            throw new InvalidOperationException($"The daemon's configuration does not read {paths.SecretsFile}.");
        }
    }

    /// <summary>
    /// Where the value of <paramref name="key"/> in use comes from: <see cref="SettingSource.Default"/> when no layer sets it
    /// or one read before the user's does (a value the user's would override), <see cref="SettingSource.User"/>, or
    /// <see cref="SettingSource.Environment"/> with the layer's name when a layer read after the user's sets it.
    /// A list is set by a layer that sets any of its items.
    /// </summary>
    public (SettingSource Source, string? Where) SourceOf(string key)
    {
        for (var index = _providers.Count - 1; index >= 0; index--)
        {
            var provider = _providers[index];
            if (!provider.TryGet(key, out _) && !provider.GetChildKeys([], key).Any())
            {
                continue;
            }

            if (index == _userFile)
            {
                return (SettingSource.User, null);
            }

            return index > _userFile ? (SettingSource.Environment, Where(provider, key)) : (SettingSource.Default, null);
        }

        return (SettingSource.Default, null);
    }

    /// <summary>
    /// The configuration the daemon would read at its next start with <paramref name="userFile"/> as the user's layer (null:
    /// none), every other layer as it is now. Built in memory: nothing is written and no layer in use is reloaded.
    /// </summary>
    public IConfigurationRoot WithUserFile(JsonObject? userFile) => Build(userFile, _providers.Count);

    /// <summary>
    /// As <see cref="WithUserFile"/>, with <c>secrets.json</c> read again from the disk as a start reads it, rather than as
    /// it was when the daemon started.
    /// </summary>
    /// <exception cref="FormatException">The file is not a JSON object the configuration can read.</exception>
    /// <exception cref="InvalidDataException">The file cannot be read as configuration.</exception>
    public IConfigurationRoot WithUserFileAndSecretsAsSaved(JsonObject? userFile) => Build(userFile, _providers.Count, secretsAsSaved: true);

    /// <summary>
    /// As <see cref="WithUserFile"/>, without the layers read after the user's (<c>secrets.json</c>, the <c>LOOM_</c>
    /// variables): the values the user's settings give, or their defaults, never the environment's.
    /// </summary>
    public IConfigurationRoot UpToUser(JsonObject userFile) => Build(userFile, _userFile + 1);

    /// <summary>
    /// As <see cref="UpToUser"/>, without the shipped <c>appsettings.json</c> files: what the user's settings and the
    /// daemon's start (command line, unprefixed environment variables) set, never a pin or default shipped with loom.
    /// </summary>
    public IConfigurationRoot UpToUserWithoutShipped(JsonObject userFile) => Build(userFile, _userFile + 1, withoutShipped: true);

    private IConfigurationRoot Build(JsonObject? userFile, int layers, bool withoutShipped = false, bool secretsAsSaved = false)
    {
        var builder = new ConfigurationBuilder();
        for (var index = 0; index < layers; index++)
        {
            if (withoutShipped && index < _userFile && IsShipped(_providers[index]))
            {
                continue;
            }

            if (secretsAsSaved && index == _secretsFile)
            {
                builder.AddJsonFile(_secretsPath, optional: true);
            }
            else if (index != _userFile)
            {
                builder.AddInMemoryCollection(Flatten(_providers[index], null));
            }
            else if (userFile is not null)
            {
                builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(userFile.ToJsonString())));
            }
        }

        return builder.Build();
    }

    // Every key and value one layer holds.
    private static IEnumerable<KeyValuePair<string, string?>> Flatten(IConfigurationProvider provider, string? parent)
    {
        foreach (var child in provider.GetChildKeys([], parent).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var key = parent is null ? child : ConfigurationPath.Combine(parent, child);
            if (provider.TryGet(key, out var value))
            {
                yield return new(key, value);
            }

            foreach (var below in Flatten(provider, key))
            {
                yield return below;
            }
        }
    }

    // A JSON file layer reads the file at this path; a path not yet created is resolved against the nearest folder that existed.
    private static bool IsFile(IConfigurationProvider provider, string path) =>
        provider is FileConfigurationProvider { Source: { Path: { } relative, FileProvider: PhysicalFileProvider physical } }
        && string.Equals(Path.GetFullPath(Path.Combine(physical.Root, relative)), path, StringComparison.Ordinal);

    // A file shipped with loom: appsettings.json, or appsettings.<environment>.json, as the host's defaults read them.
    private static bool IsShipped(IConfigurationProvider provider) =>
        provider is FileConfigurationProvider { Source.Path: { } file }
        && Path.GetFileName(file) is var name
        && name.StartsWith("appsettings.", StringComparison.Ordinal)
        && name.EndsWith(".json", StringComparison.Ordinal);

    // How the user changes a value an overriding layer sets: the LOOM_ variable, or the file.
    private static string Where(IConfigurationProvider provider, string key) => provider switch
    {
        EnvironmentVariablesConfigurationProvider => $"the environment variable LOOM_{key.Replace(":", "__", StringComparison.Ordinal)}",
        FileConfigurationProvider { Source.Path: { } file } => Path.GetFileName(file),
        _ => "the environment",
    };
}

/// <summary>Where a setting's value in use comes from.</summary>
public enum SettingSource
{
    /// <summary>
    /// No layer sets it, or one read before the user's does (the shipped <c>appsettings.json</c>, the command line): a
    /// value the user's settings would replace.
    /// </summary>
    Default,

    /// <summary>The user's settings: loom's store, or <c>loom.json</c> when the daemon fell back to it.</summary>
    User,

    /// <summary>A layer read after the user's (a <c>LOOM_</c> variable), which wins: read-only in the panel.</summary>
    Environment,
}
