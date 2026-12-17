using System.Globalization;
using System.Text;

namespace Loom.Host;

/// <summary>
/// The daemon's log as a file: a daemon the tray starts has no console, so with the setting
/// <c>LogToFile</c> it also writes every entry the logging rules let through to <c>loom.log</c> in its data folder. When an
/// entry would take the file past <c>maxBytes</c>, the file becomes <c>loom.1.log</c>, replacing the one before, and a new
/// file starts: two files at most. Each entry opens, appends and closes the file, so the daemon holds no handle on it
/// between entries and the user can read, move or delete it while the daemon runs. Writing never throws: an entry that
/// cannot be written is lost.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    /// <summary>The size at which the file rolls over, about 5 MB.</summary>
    public const long DefaultMaxBytes = 5 * 1024 * 1024;

    private readonly string _path;
    private readonly string _previous;
    private readonly TimeProvider _time;
    private readonly long _maxBytes;
    private readonly Lock _gate = new();

    /// <param name="path">The log file, <c>loom.log</c>; the one before it is <c>loom.1.log</c> beside it.</param>
    /// <param name="time">The clock of the entries' times, the daemon's.</param>
    /// <param name="maxBytes">The size at which the file rolls over.</param>
    public FileLoggerProvider(string path, TimeProvider time, long maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(time);
        _path = path;
        _previous = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + ".1" + Path.GetExtension(path));
        _time = time;
        _maxBytes = maxBytes;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        // No handle is held between entries.
    }

    private void Write(string entry)
    {
        var bytes = Encoding.UTF8.GetBytes(entry);
        lock (_gate)
        {
            try
            {
                var file = new FileInfo(_path);
                if (file.Exists && file.Length > 0 && file.Length + bytes.Length > _maxBytes)
                {
                    File.Move(_path, _previous, overwrite: true);
                }

                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
                if (!OperatingSystem.IsWindows())
                {
                    // The log may quote the sources' text: readable by its owner only, as secrets.json.
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                using var stream = new FileStream(_path, options);
                stream.Write(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Lost: a log must not stop the daemon.
            }
        }
    }

    // One entry: its local time with the offset, its level as the console writes it, its category and event, its message,
    // and the exception, if any, on the lines under it. Lines end with LF on every system.
    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        // Which levels and categories are written is the logging rules' (Logging:LogLevel), applied before this.
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var entry = new StringBuilder()
                .Append(provider._time.GetLocalNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture))
                .Append(' ').Append(Level(logLevel))
                .Append(' ').Append(category)
                .Append('[').Append(eventId.Id.ToString(CultureInfo.InvariantCulture)).Append("]: ")
                .Append(formatter(state, exception).ReplaceLineEndings("\n"))
                .Append('\n');
            if (exception is not null)
            {
                entry.Append(exception.ToString().ReplaceLineEndings("\n")).Append('\n');
            }

            provider.Write(entry.ToString());
        }

        private static string Level(LogLevel level) => level switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit",
        };
    }
}
