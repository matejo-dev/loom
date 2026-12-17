using System.Globalization;
using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Plans;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// The reading of one line: <see cref="Capture.Read"/>, a pure function of the line, the
/// time and the settings, in Italian and English. The user's zone here has summer time as Italy's (from the last Sunday of
/// March at 02:00 to the last Sunday of October at 03:00), built in the test so that no test depends on the OS time zone
/// database. Unless a test says otherwise it is Wednesday 25 November 2026, 10:00, and the day starts at 09:00.
/// </summary>
public sealed class CaptureReadTests
{
    /// <summary>+01:00, +02:00 in summer, with the transitions of Italy's.</summary>
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone(
        "loom-test-summer",
        TimeSpan.FromHours(1),
        "loom test +01 with summer time",
        "loom test +01",
        "loom test +02",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2000, 1, 1),
                new DateTime(2099, 12, 31),
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    private static readonly LoomSettings Settings = new("Dario Conti", Zone, new TimeOnly(9, 0));

    /// <summary>Wednesday 25 November 2026, 10:00 in the user's zone.</summary>
    private static readonly DateTimeOffset Now = Local(2026, 11, 25, 10, 0);

    /// <summary>A wall-clock time of the user's zone as an instant, with the offset in force then.</summary>
    public static DateTimeOffset Local(int year, int month, int day, int hour, int minute)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    private static DateTimeOffset? Expected(string? local)
    {
        if (local is null)
        {
            return null;
        }

        var t = DateTime.ParseExact(local, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return Local(t.Year, t.Month, t.Day, t.Hour, t.Minute);
    }

    private static CaptureReading Read(string text, DateTimeOffset? now = null, QuickTime? quick = null) =>
        Capture.Read(text, now ?? Now, Settings, quick);

    [Theory]
    // A day with no time is at the start of day.
    [InlineData("Chiama Luca domani", "2026-11-26 09:00")]
    [InlineData("Call Luca tomorrow", "2026-11-26 09:00")]
    [InlineData("Chiama Luca dopodomani", "2026-11-27 09:00")]
    [InlineData("Call Luca the day after tomorrow", "2026-11-27 09:00")]
    // A day and a time.
    [InlineData("Chiama Luca domani alle 15", "2026-11-26 15:00")]
    [InlineData("Call Luca tomorrow at 15:30", "2026-11-26 15:30")]
    [InlineData("Chiama Luca oggi alle 16", "2026-11-25 16:00")]
    [InlineData("Call Luca today at 11.15", "2026-11-25 11:15")]
    [InlineData("Call Luca tomorrow at 3pm", "2026-11-26 15:00")]
    // A time with no day is today, or tomorrow when already past.
    [InlineData("Chiama Luca alle 16", "2026-11-25 16:00")]
    [InlineData("Prenota la sala 10:30", "2026-11-25 10:30")]
    [InlineData("Chiama Luca alle 9", "2026-11-26 09:00")]
    [InlineData("Prenota la sala 9.45", "2026-11-26 09:45")]
    [InlineData("Call Luca at 10:00", "2026-11-26 10:00")]
    // A weekday is its next occurrence, never today; "prossimo" and "next" the same.
    [InlineData("Riunione lunedì", "2026-11-30 09:00")]
    [InlineData("Riunione lunedi prossimo", "2026-11-30 09:00")]
    [InlineData("Meeting next monday", "2026-11-30 09:00")]
    [InlineData("Meeting on Monday at 14", "2026-11-30 14:00")]
    [InlineData("Riunione mercoledì", "2026-12-02 09:00")]
    [InlineData("Report on Wednesday", "2026-12-02 09:00")]
    [InlineData("Consegna venerdì alle 17", "2026-11-27 17:00")]
    [InlineData("Spesa sabato", "2026-11-28 09:00")]
    // A date, with a year or the next such date.
    [InlineData("Consegna il 3/12", "2026-12-03 09:00")]
    [InlineData("Consegna il 3/12/2027", "2027-12-03 09:00")]
    [InlineData("Consegna il 3 dicembre", "2026-12-03 09:00")]
    [InlineData("Deliver on 3 december", "2026-12-03 09:00")]
    [InlineData("Deliver on December 3 at 11", "2026-12-03 11:00")]
    [InlineData("Rinnova il passaporto il 1/3", "2027-03-01 09:00")]
    [InlineData("Rinnova il passaporto il 1 marzo 2028", "2028-03-01 09:00")]
    // Hours from now on the clock; days, weeks and months on the calendar, at the start of day.
    [InlineData("Chiama Luca tra 2 ore", "2026-11-25 12:00")]
    [InlineData("Call Luca in 3 hours", "2026-11-25 13:00")]
    [InlineData("Chiama Luca tra un'ora", "2026-11-25 11:00")]
    [InlineData("Chiama Luca fra 3 giorni", "2026-11-28 09:00")]
    [InlineData("Call Luca in 2 weeks", "2026-12-09 09:00")]
    [InlineData("Chiama Luca tra 2 settimane alle 11", "2026-12-09 11:00")]
    [InlineData("Rinnova l'abbonamento tra un mese", "2026-12-25 09:00")]
    [InlineData("Renew the subscription in 3 months", "2027-02-25 09:00")]
    // Nothing that reads as a time.
    [InlineData("Comprare il latte", null)]
    [InlineData("Consegna il 31/2", null)]
    [InlineData("Chiama Luca alle 25", null)]
    public void A_time_in_the_line_is_read_in_the_users_zone(string text, string? expected)
    {
        var reading = Read(text);

        Assert.Equal(Expected(expected), reading.At);
        Assert.Empty(reading.Clauses);
        Assert.False(reading.TimeNotUsed);
    }

    [Theory]
    [InlineData("Chiama Luca oggi")]
    [InlineData("Call Luca today")]
    [InlineData("Rinnova il 25/11")]
    public void Today_with_no_time_once_the_day_has_started_is_now(string text)
    {
        Assert.Equal(Now, Read(text).At);
    }

    [Fact]
    public void Today_with_no_time_before_the_day_starts_is_the_start_of_day()
    {
        Assert.Equal(Local(2026, 11, 25, 9, 0), Read("Chiama Luca oggi", Local(2026, 11, 25, 7, 0)).At);
    }

    [Theory]
    [InlineData("Riunione lunedì")]
    [InlineData("Meeting monday")]
    [InlineData("Meeting next Monday")]
    public void A_weekday_typed_on_that_weekday_is_a_week_later_never_today(string text)
    {
        Assert.Equal(Local(2026, 12, 7, 9, 0), Read(text, Local(2026, 11, 30, 8, 0)).At);
    }

    [Fact]
    public void Months_add_by_the_calendar_so_a_month_after_31_january_is_the_last_day_of_february()
    {
        Assert.Equal(Local(2027, 2, 28, 9, 0), Read("Rinnova tra un mese", Local(2027, 1, 31, 10, 0)).At);
        Assert.Equal(Local(2028, 2, 29, 9, 0), Read("Renew in 1 month", Local(2028, 1, 31, 10, 0)).At);
    }

    [Fact]
    public void A_day_after_summer_time_ends_or_begins_is_read_at_the_offset_of_that_day()
    {
        // Saturday 24 October 2026, 12:00 +02:00: summer time ends on the Sunday at 03:00.
        var autumn = Read("Chiama Luca domani alle 10", Local(2026, 10, 24, 12, 0)).At;
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 10, 0, 0, TimeSpan.FromHours(1)), autumn);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 9, 0, 0, TimeSpan.Zero), autumn!.Value.ToUniversalTime());

        // Saturday 28 March 2026, 12:00 +01:00: summer time begins on the Sunday at 02:00.
        var spring = Read("Call Luca tomorrow at 10", Local(2026, 3, 28, 12, 0)).At;
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 10, 0, 0, TimeSpan.FromHours(2)), spring);
    }

    [Fact]
    public void Hours_from_now_are_hours_on_the_clock_across_the_end_of_summer_time()
    {
        // Sunday 25 October 2026, 01:30 +02:00; two hours later the wall clock shows 02:30 +01:00.
        var now = new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.FromHours(2));

        Assert.Equal(now.AddHours(2), Read("Chiama Luca tra 2 ore", now).At);
    }

    [Theory]
    [InlineData("Aggiorna la wiki quando la PR 7101 è mergiata", ReferenceKind.PullRequest, "PR 7101", "quando la PR 7101 è mergiata")]
    [InlineData("Aggiorna la wiki quando il PR 7101 è completato", ReferenceKind.PullRequest, "PR 7101", "quando il PR 7101 è completato")]
    [InlineData("Aggiorna la wiki dopo che la PR 7101 è chiusa", ReferenceKind.PullRequest, "PR 7101", "dopo che la PR 7101 è chiusa")]
    [InlineData("Appena la PR #7101 è completata, aggiorna la wiki", ReferenceKind.PullRequest, "PR #7101", "Appena la PR #7101 è completata")]
    [InlineData("Update the wiki when PR 7101 is completed", ReferenceKind.PullRequest, "PR 7101", "when PR 7101 is completed")]
    [InlineData("Update the wiki once PR 7101 is merged", ReferenceKind.PullRequest, "PR 7101", "once PR 7101 is merged")]
    [InlineData("Update the wiki after pull request 7101 is merged.", ReferenceKind.PullRequest, "pull request 7101", "after pull request 7101 is merged")]
    [InlineData("Chiudi lo sprint quando il bug 4512 è chiuso", ReferenceKind.WorkItem, "bug 4512", "quando il bug 4512 è chiuso")]
    [InlineData("Chiudi lo sprint quando il work item 4512 è done", ReferenceKind.WorkItem, "work item 4512", "quando il work item 4512 è done")]
    [InlineData("Close the sprint once work item 4512 is closed", ReferenceKind.WorkItem, "work item 4512", "once work item 4512 is closed")]
    [InlineData("Close the sprint when #4512 is done", ReferenceKind.WorkItem, "#4512", "when #4512 is done")]
    public void A_pr_or_work_item_named_by_number_with_a_completion_word_is_a_watched_trigger(
        string text, ReferenceKind kind, string reference, string clause)
    {
        var reading = Read(text);

        Assert.Equal([new CaptureClause(clause, kind, reference)], reading.Clauses);
        Assert.Equal([reference], reading.References);
        Assert.Null(reading.At);
        Assert.False(reading.TimeNotUsed);
    }

    // "!123" is a PR named by number, so its "!" opens a reference and does not
    // end the clause the way an exclamation mark ends a sentence.
    [Theory]
    [InlineData("Review the logs when !123 is merged", ReferenceKind.PullRequest, "!123", "when !123 is merged")]
    [InlineData("Rivedi i log quando la !123 è mergiata", ReferenceKind.PullRequest, "!123", "quando la !123 è mergiata")]
    public void A_pr_named_with_an_exclamation_mark_and_a_completion_word_is_a_watched_trigger(
        string text, ReferenceKind kind, string reference, string clause)
    {
        var reading = Read(text);

        Assert.Equal([new CaptureClause(clause, kind, reference)], reading.Clauses);
        Assert.Equal([reference], reading.References);
        Assert.Null(reading.At);
    }

    // With no completion word the clause is a condition, with the PR in its text.
    [Fact]
    public void A_clause_naming_a_pr_with_an_exclamation_mark_and_no_completion_word_is_a_condition_with_its_whole_text()
    {
        var reading = Read("Chiama Luca quando !123 è in staging");

        Assert.Equal([new CaptureClause("quando !123 è in staging")], reading.Clauses);
        Assert.Equal(["!123"], reading.References);
    }

    // An exclamation mark that ends a sentence still ends the clause.
    [Fact]
    public void An_exclamation_mark_that_ends_a_sentence_still_ends_the_clause()
    {
        var reading = Read("Chiama Luca dopo la riunione! Domani alle 10");

        Assert.Equal([new CaptureClause("dopo la riunione")], reading.Clauses);
        Assert.Equal((null, true), (reading.At, reading.TimeNotUsed));
    }

    [Theory]
    // "dopo la riunione con Luca" waits on a meeting with someone: CaptureMeetingClauseTests.
    [InlineData("Ask Anna about the budget after the review with Luca", "after the review with Luca")]
    [InlineData("Quando torna Sara chiedile delle ferie", "Quando torna Sara chiedile delle ferie")]
    [InlineData("Chiama Luca appena posso", "appena posso")]
    [InlineData("Chiama Luca non appena arriva il preventivo", "non appena arriva il preventivo")]
    // Ambiguous: more than a PR and its completion word, or no completion word, stays a condition with its text.
    [InlineData("Aggiorna la wiki quando la PR 7101 è mergiata e il deploy è fatto", "quando la PR 7101 è mergiata e il deploy è fatto")]
    [InlineData("Aggiorna la wiki dopo la PR 7101", "dopo la PR 7101")]
    [InlineData("Update the wiki when PR 7101 is reviewed", "when PR 7101 is reviewed")]
    // A time inside the clause is part of its text, not a time.
    [InlineData("Chiama Luca dopo la riunione di domani", "dopo la riunione di domani")]
    public void Any_other_clause_opened_by_those_words_is_a_condition_with_its_text_and_nothing_is_guessed(string text, string condition)
    {
        var reading = Read(text);

        Assert.Equal([new CaptureClause(condition)], reading.Clauses);
        Assert.Null(reading.At);
        Assert.False(reading.TimeNotUsed);
    }

    [Fact]
    public void A_time_outside_a_condition_does_not_go_with_it_unless_a_quick_time_is_picked()
    {
        const string Line = "Chiama Luca dopo la riunione, domani alle 10";

        var alone = Read(Line);
        var picked = Read(Line, quick: QuickTime.Tomorrow);

        Assert.Equal([new CaptureClause("dopo la riunione")], alone.Clauses);
        Assert.Equal((null, true), (alone.At, alone.TimeNotUsed));
        Assert.Equal([new CaptureClause("dopo la riunione")], picked.Clauses);
        Assert.Equal((Local(2026, 11, 26, 9, 0), false, QuickTime.Tomorrow), (picked.At, picked.TimeNotUsed, picked.Quick));
    }

    [Fact]
    public void A_time_outside_a_watched_trigger_does_not_go_with_it_either()
    {
        var reading = Read("Domani alle 10 aggiorna la wiki quando la PR 7101 è mergiata");

        Assert.Equal([new CaptureClause("quando la PR 7101 è mergiata", ReferenceKind.PullRequest, "PR 7101")], reading.Clauses);
        Assert.Equal((null, true), (reading.At, reading.TimeNotUsed));
    }

    [Fact]
    public void Every_pr_and_work_item_named_by_number_anywhere_is_a_reference_in_the_order_of_the_line_each_once()
    {
        var reading = Read("Rivedi la PR 7101, il bug 4512, !7102, AB#4513, WI 4514, la user story 4515 e di nuovo la PR 7101 venerdì");

        Assert.Equal(["PR 7101", "bug 4512", "!7102", "AB#4513", "WI 4514", "user story 4515"], reading.References);
        Assert.Empty(reading.Clauses);
        Assert.Equal(Local(2026, 11, 27, 9, 0), reading.At);
    }

    [Theory]
    [InlineData("  Domani alle 10 chiama Luca per la PR 7101  ", "Domani alle 10 chiama Luca per la PR 7101")]
    [InlineData("Aggiorna la wiki quando la PR 7101 è mergiata", "Aggiorna la wiki quando la PR 7101 è mergiata")]
    [InlineData("Comprare il latte", "Comprare il latte")]
    public void The_description_is_the_line_as_typed_with_nothing_cut_out_of_it(string text, string description)
    {
        Assert.Equal(description, Read(text).Text);
    }

    [Fact]
    public void The_quick_times_are_this_afternoon_tomorrow_monday_and_in_a_week_each_at_the_start_of_day_but_the_first()
    {
        Assert.Equal(
            [
                new CaptureQuick(QuickTime.ThisAfternoon, Local(2026, 11, 25, 14, 0)),
                new CaptureQuick(QuickTime.Tomorrow, Local(2026, 11, 26, 9, 0)),
                new CaptureQuick(QuickTime.Monday, Local(2026, 11, 30, 9, 0)),
                new CaptureQuick(QuickTime.InAWeek, Local(2026, 12, 2, 9, 0)),
            ],
            Read("Comprare il latte").QuickTimes);
    }

    [Fact]
    public void This_afternoon_is_not_offered_from_14_00_and_monday_on_a_monday_is_the_next_one()
    {
        Assert.Equal(
            [QuickTime.Tomorrow, QuickTime.Monday, QuickTime.InAWeek],
            Read("Comprare il latte", Local(2026, 11, 25, 14, 0)).QuickTimes.Select(q => q.Quick));
        Assert.Equal(
            Local(2026, 12, 7, 9, 0),
            Read("Comprare il latte", Local(2026, 11, 30, 10, 0)).QuickTimes.Single(q => q.Quick == QuickTime.Monday).At);
    }

    [Fact]
    public void A_quick_time_picked_replaces_the_time_typed_and_gives_a_line_with_no_date_its_time()
    {
        var replaced = Read("Chiama Luca domani alle 10", quick: QuickTime.InAWeek);
        var given = Read("Comprare il latte", quick: QuickTime.ThisAfternoon);

        Assert.Equal((Local(2026, 12, 2, 9, 0), QuickTime.InAWeek), (replaced.At, replaced.Quick));
        Assert.Equal((Local(2026, 11, 25, 14, 0), QuickTime.ThisAfternoon), (given.At, given.Quick));
        Assert.Null(Read("Comprare il latte").Quick);
    }

    [Fact]
    public void This_afternoon_picked_from_14_00_is_refused()
    {
        Assert.Throws<LoomCommandException>(() => Read("Comprare il latte", Local(2026, 11, 25, 15, 0), QuickTime.ThisAfternoon));
    }

    [Fact]
    public void A_line_with_no_date_and_no_trigger_reads_nothing_but_its_text()
    {
        var reading = Read("Comprare il latte");

        Assert.Equal(("Comprare il latte", (DateTimeOffset?)null, false, (QuickTime?)null), (reading.Text, reading.At, reading.TimeNotUsed, reading.Quick));
        Assert.Empty(reading.Clauses);
        Assert.Empty(reading.References);
    }
}
