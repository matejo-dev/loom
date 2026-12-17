using System.Diagnostics;
using System.IO;

namespace Loom.Shell.Windows;

/// <summary>
/// Starts the daemon as the tray owns it: with no window, from its own folder so that it finds its
/// <c>appsettings.json</c>, with the tray's environment (the same <c>LOOM_</c> variables, so the same folders and port) and
/// <c>LOOM_LogToFile</c>, since it has no console to write its log to: it writes <c>loom.log</c> in its data folder.
/// </summary>
internal static class DaemonProcess
{
    /// <exception cref="System.ComponentModel.Win32Exception">The executable is missing or cannot run.</exception>
    public static Process Start(string path)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
        };
        start.Environment["LOOM_LogToFile"] = "true";
        return Process.Start(start) ?? throw new InvalidOperationException($"{path} did not start.");
    }
}
