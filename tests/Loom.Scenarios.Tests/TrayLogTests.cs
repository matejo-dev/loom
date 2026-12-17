using System.Text;
using Loom.Shell.Windows.TrayApi;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The tray's own log, <c>tray.log</c> beside <c>loom.log</c>: one line per entry with the local
/// time first, rolled over to <c>tray.1.log</c> at its size, and never a failure of the tray when it cannot be written.
/// </summary>
public sealed class TrayLogTests : IDisposable
{
    // The log writes no byte-order mark; the files the tests write beforehand have none either, so sizes are exact.
    private static readonly Encoding NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly TempFolder _folder = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 9, 3, 14, TimeSpan.Zero));

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Each_entry_is_one_line_with_the_local_time_and_its_offset_first_appended_to_what_is_there()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var log = new TrayLog(_folder.File("tray.log"), _time);

        log.Write("tray started");
        _time.Advance(TimeSpan.FromSeconds(5));
        log.Write("loom answers");

        Assert.Equal(
            "2026-11-27T09:03:14.000+00:00 tray started\n2026-11-27T09:03:19.000+00:00 loom answers\n",
            File.ReadAllText(log.Path, Encoding.UTF8));
    }

    [Fact]
    public void A_missing_folder_is_made()
    {
        var log = new TrayLog(Path.Combine(_folder.Path, "data", "tray.log"), _time);

        log.Write("tray started");

        Assert.True(File.Exists(log.Path));
    }

    [Fact]
    public void At_its_size_the_log_becomes_tray_1_log_replacing_the_one_before_and_a_new_one_starts()
    {
        var log = new TrayLog(_folder.File("tray.log"), _time);
        File.WriteAllText(log.Previous, "the oldest", NoBom);
        File.WriteAllText(log.Path, new string('x', (int)TrayLog.MaxBytes), NoBom);

        log.Write("after the roll");

        Assert.Equal(_folder.File("tray.1.log"), log.Previous);
        Assert.Equal(TrayLog.MaxBytes, new FileInfo(log.Previous).Length);
        Assert.EndsWith(" after the roll\n", File.ReadAllText(log.Path, Encoding.UTF8), StringComparison.Ordinal);
        Assert.Single(File.ReadAllLines(log.Path, Encoding.UTF8));
    }

    [Fact]
    public void Under_its_size_the_log_is_not_rolled()
    {
        var log = new TrayLog(_folder.File("tray.log"), _time);
        File.WriteAllText(log.Path, new string('x', (int)TrayLog.MaxBytes - 1), NoBom);

        log.Write("still here");

        Assert.False(File.Exists(log.Previous));
        Assert.EndsWith(" still here\n", File.ReadAllText(log.Path, Encoding.UTF8), StringComparison.Ordinal);
    }

    [Fact]
    public void A_log_that_cannot_be_written_is_skipped_without_failing_the_tray()
    {
        // A file where the log's folder should be: the folder cannot be made, on every system.
        File.WriteAllText(_folder.File("blocker"), "not a folder", NoBom);
        var log = new TrayLog(Path.Combine(_folder.File("blocker"), "tray.log"), _time);

        var thrown = Record.Exception(() => log.Write("tray started"));

        Assert.Null(thrown);
    }
}
