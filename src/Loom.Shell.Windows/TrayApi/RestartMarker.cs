using System.IO;

namespace Loom.Shell.Windows.TrayApi;

/// <summary>
/// The tray's side of a restart the panel asked for: the daemon leaves <see cref="FileName"/> in its
/// data folder as it stops, and the tray, seeing it stopped, starts it again once, taking the mark first. Without the mark
/// a daemon that stops is not restarted by the tray. In this folder so that the scenarios compile
/// it and check it against the daemon.
/// </summary>
internal static class RestartMarker
{
    /// <summary>The daemon's <c>SettingsApi.RestartMarkFile</c>: the tray references no project of the daemon's.</summary>
    public const string FileName = "loom.restart";

    /// <summary>True once when the daemon left the mark of a restart in <paramref name="dataDir"/>, which it removes.</summary>
    public static bool Take(string dataDir)
    {
        var mark = Path.Combine(dataDir, FileName);
        try
        {
            if (!File.Exists(mark))
            {
                return false;
            }

            File.Delete(mark);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in place: the tray asks again at its next read.
            return false;
        }
    }
}
