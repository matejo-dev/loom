namespace Loom.Host;

/// <summary>
/// How the daemon reads its configuration, shared by the daemon and by
/// <c>Loom.Host open</c>, which must find the daemon where the daemon itself listens: over the sources the host already
/// holds (<c>appsettings.json</c>, the environment, the command line), the user's <c>loom.json</c>, then
/// <c>secrets.json</c>, then the <c>LOOM_</c> environment variables.
/// </summary>
public static class LoomConfiguration
{
    /// <summary>The daemon's port when no setting names one.</summary>
    public const int DefaultPort = 47821;

    /// <summary>Adds the user's files and the <c>LOOM_</c> variables to <paramref name="configuration"/>; returns the folders.</summary>
    public static LoomPaths AddUserSources(IConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var paths = LoomPaths.Resolve(configuration);

        // secrets.json is read as configuration for the providers' keys and for the opener; the daemon's own token has its
        // own reader, which also writes it at the first start.
        configuration
            .AddJsonFile(paths.UserSettingsFile, optional: true)
            .AddJsonFile(paths.SecretsFile, optional: true)
            .AddEnvironmentVariables("LOOM_");
        return paths;
    }

    /// <summary>The port the daemon listens on, on <c>127.0.0.1</c>: the setting <c>Port</c>, else <see cref="DefaultPort"/>.</summary>
    public static int Port(IConfiguration configuration) => configuration.GetValue<int?>("Port") ?? DefaultPort;
}
