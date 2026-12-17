using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace Loom.Host;

/// <summary>
/// How the daemon reads its configuration, shared by the daemon and by
/// <c>Loom.Host open</c>, which must find the daemon where the daemon itself listens: over the sources the host already
/// holds (<c>appsettings.json</c>, the command line), the user's <c>loom.json</c>, then <c>secrets.json</c>, then the
/// <c>LOOM_</c> environment variables.
/// </summary>
/// <remarks>
/// The environment reaches loom's settings through <c>LOOM_</c> variables only (ADR 0006). The host's default source of
/// every variable, unprefixed, is taken out: configuration keys ignore case, so <c>USERNAME</c>, which Windows sets to
/// the login name, would be the user's name and <c>PORT</c> the port, with nothing saying so. The prefixed sources the
/// host reads for itself (<c>ASPNETCORE_</c>, <c>DOTNET_</c>) stay.
/// </remarks>
public static class LoomConfiguration
{
    /// <summary>The daemon's port when no setting names one.</summary>
    public const int DefaultPort = 47821;

    /// <summary>
    /// Takes the unprefixed environment out of <paramref name="configuration"/>, then adds the user's files and the
    /// <c>LOOM_</c> variables; returns the folders.
    /// </summary>
    public static LoomPaths AddUserSources(IConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var everyVariable in configuration.Sources.OfType<EnvironmentVariablesConfigurationSource>().Where(s => string.IsNullOrEmpty(s.Prefix)).ToList())
        {
            configuration.Sources.Remove(everyVariable);
        }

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
