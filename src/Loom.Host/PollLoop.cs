using Loom.Core.Application;
using Loom.Store.Sqlite;

namespace Loom.Host;

/// <summary>
/// A timer of the daemon: every <see cref="PollSchedule.Tick"/> it asks its schedule whether its
/// work is due and, if so, runs it. The core has no timers of its own.
/// </summary>
internal abstract class TickLoop(PollSchedule schedule, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastStarted = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            // The next tick is armed before the work runs, so work that outlasts the tick is followed at once by the next
            // check, and a clock moved forward while it runs wakes the loop.
            var tick = Task.Delay(PollSchedule.Tick, time, stoppingToken);

            var now = time.GetUtcNow();
            if (schedule.IsDue(lastStarted, now))
            {
                lastStarted = now;
                try
                {
                    await RunAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // One failed run must not stop the daemon, nor must a cancellation that is not the daemon's own stop:
                    // the next due run tries again.
                    Failed(ex);
                }
            }

            try
            {
                await tick.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The work the loop runs when it is due.</summary>
    protected abstract Task RunAsync(CancellationToken cancellationToken);

    /// <summary>Logs a run that failed.</summary>
    protected abstract void Failed(Exception exception);
}

/// <summary>The poll loop: a poll at start and whenever the poll interval has elapsed.</summary>
internal sealed partial class PollLoop(LoomApp app, PollSchedule schedule, TimeProvider time, ILogger<PollLoop> logger)
    : TickLoop(schedule, time)
{
    protected override Task RunAsync(CancellationToken cancellationToken) => app.RunPollAsync(cancellationToken);

    protected override void Failed(Exception exception) => LogPollFailed(logger, exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The poll failed; the next due poll tries again.")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);
}

/// <summary>
/// The calendar's loop: at every tick it asks the core for a read, and the core reads when its
/// schedule says one is due (at start; every <c>Calendar:ReadEveryMinutes</c> while a meeting of today is still to end; else
/// at the next start of day). It does nothing when no calendar is read.
/// </summary>
internal sealed partial class CalendarLoop(LoomApp app, CalendarPort port, TimeProvider time, ILogger<CalendarLoop> logger)
    : TickLoop(new PollSchedule(PollSchedule.Tick), time)
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        port.Source is null ? Task.CompletedTask : base.ExecuteAsync(stoppingToken);

    protected override Task RunAsync(CancellationToken cancellationToken) => app.ReadCalendarAsync(cancellationToken);

    protected override void Failed(Exception exception) => LogReadFailed(logger, exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The calendar read failed; the next due read tries again.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}

/// <summary>
/// The Teams chats' loop: a read at start and every <c>Chats:ReadEveryMinutes</c>, each
/// logged with what it read, what waits for the next read and the channel messages it skipped. It does nothing
/// when the chats are never read.
/// </summary>
internal sealed partial class ChatsLoop(LoomApp app, ChatPort port, ChatsSettings settings, TimeProvider time, ILogger<ChatsLoop> logger)
    : TickLoop(new PollSchedule(settings.ReadEvery > TimeSpan.Zero ? settings.ReadEvery : PollSchedule.Tick), time)
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        port.Source is null ? Task.CompletedTask : base.ExecuteAsync(stoppingToken);

    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        if (await app.ReadChatsAsync(cancellationToken).ConfigureAwait(false) is { } read)
        {
            LogRead(logger, read.Read, read.Waiting, read.Failed, read.ChannelHitsSkipped);
        }
    }

    protected override void Failed(Exception exception) => LogReadFailed(logger, exception);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Teams chats read: {Read} chat(s) read, {Waiting} waiting for the next read, {Failed} failed, {ChannelHits} channel message(s) skipped.")]
    private static partial void LogRead(ILogger logger, int read, int waiting, int failed, int channelHits);

    [LoggerMessage(Level = LogLevel.Error, Message = "The Teams chats read failed; the next due read tries again.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}

/// <summary>Checks at start and every hour for a copy of the database for the user's day.</summary>
internal sealed partial class DailyCopyLoop(SqliteStore store, DaemonSettings settings, TimeProvider time, ILogger<DailyCopyLoop> logger)
    : TickLoop(new PollSchedule(TimeSpan.FromHours(1)), time)
{
    private readonly TimeProvider _time = time;

    protected override Task RunAsync(CancellationToken cancellationToken)
    {
        var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), settings.Settings.TimeZone);
        if (store.CopyDaily(DateOnly.FromDateTime(local.DateTime)) is { } path)
        {
            LogCopyMade(logger, path);
        }

        return Task.CompletedTask;
    }

    protected override void Failed(Exception exception) => LogCopyFailed(logger, exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Made the daily copy at {Path}.")]
    private static partial void LogCopyMade(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily copy failed. The next check tries again.")]
    private static partial void LogCopyFailed(ILogger logger, Exception exception);
}
