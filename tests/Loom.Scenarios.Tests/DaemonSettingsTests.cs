using Loom.Core.Capturing;
using Loom.Core.MeetingMemory;
using Loom.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>The daemon's per-user settings and what it does with a value it cannot use.</summary>
public sealed class DaemonSettingsTests
{
    private static readonly TimeZoneInfo MachineZone =
        TimeZoneInfo.CreateCustomTimeZone("loom-machine+02", TimeSpan.FromHours(2), "machine", "machine");

    [Fact]
    public void Without_optional_keys_the_owner_is_the_os_user_the_zone_the_systems_and_the_day_starts_at_nine()
    {
        var settings = Read(new() { ["UserName"] = "Dario Conti" });

        Assert.Equal(Environment.UserName, settings.Owner.Value);
        Assert.Equal("Dario Conti", settings.Settings.UserName);
        Assert.Same(MachineZone, settings.Settings.TimeZone);
        Assert.Equal(new TimeOnly(9, 0), settings.Settings.StartOfDay);
    }

    [Fact]
    public void Without_a_user_name_the_daemon_does_not_start_and_says_which_key_to_set()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { ["Owner"] = "dario" }));

        Assert.Contains("UserName", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_zone_id_of_this_system_is_used()
    {
        // InvariantGlobalization leaves no IANA/Windows translation, so each system takes its own id form.
        var id = OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Rome";

        var zone = Read(new() { ["UserName"] = "Dario Conti", ["TimeZone"] = id }).Settings.TimeZone;

        Assert.Equal(TimeSpan.FromHours(1), zone.BaseUtcOffset);
    }

    [Fact]
    public void An_unknown_zone_stops_the_daemon_and_names_the_id_form_this_system_takes()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["UserName"] = "Dario Conti", ["TimeZone"] = "Nowhere/Atlantis" }));

        Assert.Contains("Nowhere/Atlantis", ex.Message, StringComparison.Ordinal);
        Assert.Contains(OperatingSystem.IsWindows() ? "Windows id" : "IANA id", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("08:30", 8, 30)]
    [InlineData(" 18:05 ", 18, 5)]
    public void The_start_of_day_is_read_as_hours_and_minutes(string text, int hour, int minute)
    {
        var settings = Read(new() { ["UserName"] = "Dario Conti", ["StartOfDay"] = text });

        Assert.Equal(new TimeOnly(hour, minute), settings.Settings.StartOfDay);
    }

    [Fact]
    public void A_start_of_day_that_is_not_a_time_stops_the_daemon()
    {
        Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["UserName"] = "Dario Conti", ["StartOfDay"] = "9am" }));
    }

    [Fact]
    public void The_grouping_window_the_digest_time_the_stale_age_and_the_notice_threshold_are_read_and_have_their_defaults()
    {
        var defaults = Read(new() { ["UserName"] = "Dario Conti" }).Settings;
        var set = Read(new()
        {
            ["UserName"] = "Dario Conti",
            ["GroupingWindowMinutes"] = "30",
            ["DigestTime"] = "17:45",
            ["StaleAfterDays"] = "3",
            ["NoticeAfterFailures"] = "5",
        }).Settings;

        Assert.Equal(
            (TimeSpan.FromMinutes(60), TimeSpan.FromDays(7), 3),
            (defaults.GroupingWindow, defaults.StaleAfter, defaults.NoticeAfterFailures));
        Assert.Null(defaults.DigestTimes);
        Assert.Equal(
            (TimeSpan.FromMinutes(30), TimeSpan.FromDays(3), 5),
            (set.GroupingWindow, set.StaleAfter, set.NoticeAfterFailures));
        Assert.Equal([new TimeOnly(17, 45)], set.DigestTimes!);
    }

    [Fact]
    public void The_digest_times_are_read_as_a_list_which_wins_over_the_single_digest_time_of_earlier_versions()
    {
        var listed = Read(new()
        {
            ["UserName"] = "Dario Conti",
            ["DigestTimes:0"] = "08:00",
            ["DigestTimes:1"] = " 12:30 ",
            ["DigestTimes:2"] = "17:00",
            ["DigestTime"] = "18:00",
        }).Settings;

        Assert.Equal([new TimeOnly(8, 0), new TimeOnly(12, 30), new TimeOnly(17, 0)], listed.DigestTimes!);
    }

    [Theory]
    [InlineData("GroupingWindowMinutes", "an hour")]
    [InlineData("DigestTime", "5pm")]
    [InlineData("DigestTimes:1", "noon")]
    [InlineData("StaleAfterDays", "-1")]
    [InlineData("NoticeAfterFailures", "zero")]
    public void A_presenting_setting_loom_cannot_use_stops_the_daemon_and_names_the_key(string key, string value)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { ["UserName"] = "Dario Conti", [key] = value }));

        Assert.Contains(key.Split(':')[0], ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, NoDate.Digest)]
    [InlineData("digest", NoDate.Digest)]
    [InlineData("ask", NoDate.Ask)]
    [InlineData(" List ", NoDate.List)]
    public void What_a_line_with_no_date_does_is_read_from_quick_add_no_date_digest_by_default(string? text, NoDate expected)
    {
        Assert.Equal(expected, Read(new() { ["UserName"] = "Dario Conti", ["QuickAdd:NoDate"] = text }).Settings.NoDate);
    }

    // The source a transcript watch tries first, and what loom does when it
    // has none, read at start in any case; Teams and ask by default.
    [Theory]
    [InlineData(null, null, TranscriptService.Teams, TranscriptWhenMissing.Ask)]
    [InlineData("teams", "ask", TranscriptService.Teams, TranscriptWhenMissing.Ask)]
    [InlineData(" Fireflies ", "OTHER", TranscriptService.Fireflies, TranscriptWhenMissing.Other)]
    [InlineData("fireflies", "nothing", TranscriptService.Fireflies, TranscriptWhenMissing.Nothing)]
    public void The_first_transcript_source_and_what_loom_does_when_it_has_none_are_read_teams_and_ask_by_default(
        string? primary, string? whenMissing, TranscriptService expectedPrimary, TranscriptWhenMissing expectedWhenMissing)
    {
        var settings = Read(new() { ["UserName"] = "Dario Conti", ["Transcripts:Primary"] = primary, ["Transcripts:WhenMissing"] = whenMissing }).Settings;

        Assert.Equal((expectedPrimary, expectedWhenMissing), (settings.TranscriptPrimary, settings.WhenTranscriptMissing));
    }

    [Theory]
    [InlineData("Transcripts:Primary", "zoom", "teams or fireflies")]
    [InlineData("Transcripts:WhenMissing", "later", "ask, other or nothing")]
    public void A_transcript_source_choice_loom_does_not_know_stops_the_daemon_and_names_the_key_and_the_choices(string key, string value, string choices)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { ["UserName"] = "Dario Conti", [key] = value }));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
        Assert.Contains(choices, ex.Message, StringComparison.Ordinal);
    }

    // Checked at start like every setting; the poll asks the panel's settings again each time.
    [Theory]
    [InlineData(null, 7)]
    [InlineData("1", 1)]
    [InlineData(" 30 ", 30)]
    public void The_days_a_missing_transcript_is_listed_are_read_from_transcripts_missing_days_kept_seven_by_default(string? text, int expected)
    {
        var settings = Read(new() { ["UserName"] = "Dario Conti", ["Transcripts:MissingDaysKept"] = text }).Settings;

        Assert.Equal(expected, settings.MissingTranscriptDaysKept());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    [InlineData("a week")]
    [InlineData("1.5")]
    public void Days_a_missing_transcript_is_listed_outside_one_to_thirty_stop_the_daemon_and_name_the_key(string value)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { ["UserName"] = "Dario Conti", ["Transcripts:MissingDaysKept"] = value }));

        Assert.Contains("Transcripts:MissingDaysKept", ex.Message, StringComparison.Ordinal);
        Assert.Contains("1 to 30", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_no_date_choice_loom_does_not_know_stops_the_daemon_and_names_the_key_and_the_choices()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { ["UserName"] = "Dario Conti", ["QuickAdd:NoDate"] = "never" }));

        Assert.Contains("QuickAdd:NoDate", ex.Message, StringComparison.Ordinal);
        Assert.Contains("digest, ask or list", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData(" False ", false)]
    public void Claude_code_sessions_are_read_unless_switched_off(string? text, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sources:ClaudeCode:Enabled"] = text }).Build();

        Assert.Equal(expected, SessionFeedSettings.Enabled(configuration));
    }

    [Fact]
    public void A_switch_of_the_sessions_that_is_not_true_or_false_stops_the_daemon_and_names_the_key()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sources:ClaudeCode:Enabled"] = "no" }).Build();

        var ex = Assert.Throws<DaemonConfigurationException>(() => SessionFeedSettings.Enabled(configuration));

        Assert.Contains("Sources:ClaudeCode:Enabled", ex.Message, StringComparison.Ordinal);
    }

    private static DaemonSettings Read(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var time = new FakeTimeProvider();
        time.SetLocalTimeZone(MachineZone);
        return DaemonSettings.Read(configuration, time);
    }
}
