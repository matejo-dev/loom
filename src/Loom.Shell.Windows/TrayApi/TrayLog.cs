using System.Globalization;
using System.IO;
using System.Text;

namespace Loom.Shell.Windows.TrayApi;

/// <summary>
/// The tray's own log, <c>tray.log</c> in the daemon's data folder beside <c>loom.log</c>: when the
/// tray started and how long after Windows, whether it found the daemon answering, when it started the daemon and how that
/// ended, the shortcut it could not take, and any error nothing else caught. It exists so that a tray that did not start
/// at login, or stopped, leaves a trace. One line per entry, local time with its offset first; at <see cref="MaxBytes"/>
/// the file becomes <c>tray.1.log</c>, replacing the one before. Writing never fails the tray: a log that cannot be
/// written is skipped. Nothing secret is written: the token is never passed here.
/// </summary>
internal sealed class TrayLog(string path, TimeProvider time)
{
    /// <summary>The size at which the log is rolled over to <c>tray.1.log</c>.</summary>
    public const long MaxBytes = 1_000_000;

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();

    /// <summary>The log's file.</summary>
    public string Path => path;

    /// <summary>The file the log rolls over to.</summary>
    public string Previous => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(path) ?? string.Empty,
        System.IO.Path.GetFileNameWithoutExtension(path) + ".1" + System.IO.Path.GetExtension(path));

    /// <summary>Appends one entry; a message of several lines (an exception) is written as it is.</summary>
    public void Write(string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{time.GetLocalNow():yyyy-MM-dd'T'HH:mm:ss.fffzzz} {message}\n");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? ".");
                var file = new FileInfo(path);
                if (file.Exists && file.Length >= MaxBytes)
                {
                    File.Move(path, Previous, overwrite: true);
                }

                File.AppendAllText(path, line, Utf8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The log is a help, not a duty: the tray goes on without it.
            }
        }
    }
}
