using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Loom.Shell.Windows.TrayApi;

namespace Loom.Shell.Windows;

/// <summary>
/// Reads where the daemon answers and its local API token from the files the daemon itself reads and writes, by the
/// daemon's rules (Loom.Host's <c>LoomPaths</c>, <c>LocalApiToken</c> and <c>Program</c>; docs/configuration.md, "Folders and the local token"):
/// the configuration folder is <c>LOOM_CONFIG_DIR</c>, else <c>ApplicationData/loom</c>; the token is
/// <c>LocalApiToken</c> in its <c>secrets.json</c>; the port is <c>LOOM_PORT</c>, else <c>Port</c> in its
/// <c>loom.json</c>, else 47821. The token is read, never written, logged or shown. The daemon's executable, which the tray
/// starts, is found the same way (<see cref="DaemonPath"/>), and so is the quick-add shortcut
/// (<see cref="QuickAddHotkey"/>).
/// </summary>
internal static class DaemonFiles
{
    private const int DefaultPort = 47821;

    /// <summary>Read again at every call: the daemon writes its token at its first start, which may come after the tray's.</summary>
    public static DaemonAddress Read()
    {
        var configDir = ConfigDir();
        var port = Port(Environment.GetEnvironmentVariable("LOOM_PORT"))
            ?? Port(Setting(Path.Combine(configDir, "loom.json"), "Port"))
            ?? DefaultPort;
        var token = Setting(Path.Combine(configDir, "secrets.json"), "LocalApiToken");

        return new DaemonAddress(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/")),
            string.IsNullOrEmpty(token) ? null : token);
    }

    /// <summary>
    /// The daemon's executable: <c>LOOM_DAEMONPATH</c>, else <c>DaemonPath</c> in <c>loom.json</c> (environment variables in it
    /// such as <c>%LOCALAPPDATA%</c> are expanded), else <c>Loom.Host.exe</c> in the <c>loom</c> folder beside the tray's own
    /// folder: <c>%LOCALAPPDATA%\Programs\loom</c> beside <c>%LOCALAPPDATA%\Programs\loom-tray</c>, as the packages lay them out.
    /// </summary>
    public static string DaemonPath()
    {
        var configured = Environment.GetEnvironmentVariable("LOOM_DAEMONPATH") is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : Setting(Path.Combine(ConfigDir(), "loom.json"), "DaemonPath");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured.Trim()));
        }

        var trayFolder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return Path.Combine(Path.GetDirectoryName(trayFolder) ?? trayFolder, "loom", "Loom.Host.exe");
    }

    /// <summary>
    /// The daemon's data folder, by the daemon's rule (<c>LoomPaths</c>): <c>LOOM_DATA_DIR</c>, else <c>loom</c> under
    /// <c>%LOCALAPPDATA%</c>. The daemon leaves there the mark of a restart the panel asked for (<see cref="TrayApi.RestartMarker"/>).
    /// </summary>
    public static string DataDir() =>
        Environment.GetEnvironmentVariable("LOOM_DATA_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "loom");

    /// <summary>
    /// The quick-add shortcut's text, read like <see cref="DaemonPath"/>:
    /// <c>LOOM_QUICKADDHOTKEY</c>, else <c>QuickAddHotkey</c> in <c>loom.json</c>, else <see cref="Shortcut.Default"/>.
    /// Read when the tray starts, and again each time it starts the daemon. <c>none</c> is returned as it is:
    /// the tray takes it for no shortcut.
    /// </summary>
    public static string QuickAddHotkey()
    {
        var configured = Environment.GetEnvironmentVariable("LOOM_QUICKADDHOTKEY") is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : Setting(Path.Combine(ConfigDir(), "loom.json"), "QuickAddHotkey");
        return string.IsNullOrWhiteSpace(configured) ? Shortcut.Default : configured.Trim();
    }

    private static string ConfigDir() =>
        Environment.GetEnvironmentVariable("LOOM_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "loom");

    private static int? Port(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535 ? port : null;

    // A top-level key of a JSON settings file, matched ignoring case as configuration keys are; null when the file is
    // missing, being written or not JSON. A number comes back as its text, since configuration accepts both.
    private static string? Setting(string file, string key)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => null,
                    };
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
