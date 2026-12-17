namespace Loom.Host;

/// <summary>
/// The per-user folders of the daemon. Configuration and secrets live under ApplicationData/loom,
/// state (database, lock file) under LocalApplicationData/loom; LOOM_CONFIG_DIR and LOOM_DATA_DIR override them, as
/// configuration keys (the command line) or as environment variables, read here by their full name since loom's
/// configuration does not hold the unprefixed environment.
/// </summary>
public sealed record LoomPaths(string ConfigDir, string DataDir)
{
    public string SecretsFile => Path.Combine(ConfigDir, "secrets.json");

    public string UserSettingsFile => Path.Combine(ConfigDir, "loom.json");

    public string LockFile => Path.Combine(DataDir, "loom.lock");

    public string DatabaseFile => Path.Combine(DataDir, "loom.db");

    /// <summary>The daemon's log when it writes one (setting <c>LogToFile</c>); the one before is <c>loom.1.log</c>.</summary>
    public string LogFile => Path.Combine(DataDir, "loom.log");

    public static LoomPaths Resolve(IConfiguration configuration) => Resolve(configuration, Environment.GetEnvironmentVariable);

    /// <summary><see cref="Resolve(IConfiguration)"/> with <paramref name="environment"/> as the process's variables.</summary>
    public static LoomPaths Resolve(IConfiguration configuration, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var configDir = NonEmpty(configuration["LOOM_CONFIG_DIR"]) ?? environment("LOOM_CONFIG_DIR");
        var dataDir = NonEmpty(configuration["LOOM_DATA_DIR"]) ?? environment("LOOM_DATA_DIR");

        return new LoomPaths(
            string.IsNullOrWhiteSpace(configDir)
                ? PerUser(Environment.SpecialFolder.ApplicationData)
                : configDir,
            string.IsNullOrWhiteSpace(dataDir)
                ? PerUser(Environment.SpecialFolder.LocalApplicationData)
                : dataDir);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // DoNotVerify: without it a folder that does not exist yet, as on a new Linux account, comes back as an empty path, and
    // loom's files would go to the current folder.
    private static string PerUser(Environment.SpecialFolder folder) =>
        Path.Combine(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), "loom");
}
