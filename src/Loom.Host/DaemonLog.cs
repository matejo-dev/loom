namespace Loom.Host;

/// <summary>
/// The daemon's own entries about its life, so that <c>loom.log</c> says when it started, why it stopped and why it could
/// not start: a daemon the tray starts has no console to say it on.
/// </summary>
internal static partial class DaemonLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "loom started: version {Version}, listening on {Address}.")]
    public static partial void Started(ILogger logger, string version, string address);

    [LoggerMessage(Level = LogLevel.Information, Message = "loom stops: the tray asked it to (POST /tray/shutdown).")]
    public static partial void StopAsked(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "loom stops to start again: the panel asked it to (POST /tray/restart).")]
    public static partial void RestartAsked(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "loom cannot start: {Reason}")]
    public static partial void CannotStart(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "loom starts with its settings from loom.json, not its store: {Reason}")]
    public static partial void SettingsFromFile(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "loom.json was not written as the copy of the settings in loom's store: {Reason}")]
    public static partial void CopyNotWritten(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "loom's store did not take the settings saved in loom.json: {Reason}")]
    public static partial void StoreNotUpdated(ILogger logger, string reason);
}
