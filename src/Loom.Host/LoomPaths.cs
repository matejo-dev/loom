namespace Loom.Host;

/// <summary>
/// The per-user folders of the daemon. Configuration and secrets live under ApplicationData/loom,
/// state (database, lock file) under LocalApplicationData/loom; LOOM_CONFIG_DIR and LOOM_DATA_DIR override them.
/// </summary>
public sealed record LoomPaths(string ConfigDir, string DataDir)
{
    public string SecretsFile => Path.Combine(ConfigDir, "secrets.json");

    public string UserSettingsFile => Path.Combine(ConfigDir, "loom.json");

    public string LockFile => Path.Combine(DataDir, "loom.lock");

    public string DatabaseFile => Path.Combine(DataDir, "loom.db");

    /// <summary>The daemon's log when it writes one (setting <c>LogToFile</c>); the one before is <c>loom.1.log</c>.</summary>
    public string LogFile => Path.Combine(DataDir, "loom.log");

    public static LoomPaths Resolve(IConfiguration configuration)
    {
        var configDir = configuration["LOOM_CONFIG_DIR"];
        var dataDir = configuration["LOOM_DATA_DIR"];

        return new LoomPaths(
            string.IsNullOrWhiteSpace(configDir)
                ? PerUser(Environment.SpecialFolder.ApplicationData)
                : configDir,
            string.IsNullOrWhiteSpace(dataDir)
                ? PerUser(Environment.SpecialFolder.LocalApplicationData)
                : dataDir);
    }

    // DoNotVerify: without it a folder that does not exist yet, as on a new Linux account, comes back as an empty path, and
    // loom's files would go to the current folder.
    private static string PerUser(Environment.SpecialFolder folder) =>
        Path.Combine(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), "loom");
}
