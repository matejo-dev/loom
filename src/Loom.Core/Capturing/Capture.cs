using System.Globalization;
using System.Text.RegularExpressions;
using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Intake;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Watching;

namespace Loom.Core.Capturing;

/// <summary>
/// Writing something down in one line: the line's reading, a pure function of the line, the time
/// and the user's settings, and the step and words that reading makes once its PRs and work items were looked up. The
/// preview defers lookups that cost a run. A clause that is not plainly a
/// PR or work item and its completion word stays a condition with its text, and what does not read as a time is not one.
/// </summary>
public static partial class Capture
{
    // The words of the box: the quick times, "No reminder", and the reading's parts.
    private const string NoReminderLabel = "No reminder";

    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["lunedi"] = DayOfWeek.Monday,
        ["martedi"] = DayOfWeek.Tuesday,
        ["mercoledi"] = DayOfWeek.Wednesday,
        ["giovedi"] = DayOfWeek.Thursday,
        ["venerdi"] = DayOfWeek.Friday,
        ["sabato"] = DayOfWeek.Saturday,
        ["domenica"] = DayOfWeek.Sunday,
        ["monday"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday,
    };

    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["gennaio"] = 1, ["febbraio"] = 2, ["marzo"] = 3, ["aprile"] = 4, ["maggio"] = 5, ["giugno"] = 6,
        ["luglio"] = 7, ["agosto"] = 8, ["settembre"] = 9, ["ottobre"] = 10, ["novembre"] = 11, ["dicembre"] = 12,
        ["january"] = 1, ["february"] = 2, ["march"] = 3, ["april"] = 4, ["may"] = 5, ["june"] = 6,
        ["july"] = 7, ["august"] = 8, ["september"] = 9, ["october"] = 10, ["november"] = 11, ["december"] = 12,
    };

    /// <summary>
    /// What <paramref name="text"/>, typed at <paramref name="now"/>, says, with
    /// <paramref name="quick"/> applied when the user picked a quick time:
    /// <list type="bullet">
    /// <item>a day (<c>oggi</c>/<c>today</c>, <c>domani</c>/<c>tomorrow</c>, <c>dopodomani</c>, a weekday's next
    /// occurrence, never today, a date with a year or the next such date, <c>tra</c>/<c>fra</c>/<c>in</c> N days, weeks or
    /// months on the calendar) at the start of day, or now when that is today and the day has started;</item>
    /// <item>a time (<c>alle 10</c>, <c>at 10</c>, <c>10:30</c>, <c>10.30</c>) on that day, or today, or tomorrow when it
    /// has passed; N hours from now on the clock;</item>
    /// <item>clauses opened by <c>quando</c>, <c>dopo che</c>, <c>dopo</c>, <c>appena</c>, <c>non appena</c>,
    /// <c>when</c>, <c>once</c>, <c>after</c> up to a comma, semicolon, full stop or the end: a watched PR or work item
    /// when the clause is exactly one named by number and its completion word, a condition otherwise; a time outside them
    /// does not go with them, and is not used, unless a quick time is picked;</item>
    /// <item>every PR or work item named by number, in the forms the trackers read.</item>
    /// </list>
    /// The first day and the first time in the line count; the line itself is the description, as typed.
    /// </summary>
    /// <exception cref="LoomCommandException"><paramref name="quick"/> is not offered now ("this afternoon" from 14:00 on).</exception>
    public static CaptureReading Read(string text, DateTimeOffset now, LoomSettings settings, QuickTime? quick = null) =>
        Read(text, now, settings, quick, _ => false);

    // A key form counts only if a configured tracker claims it.
    internal static CaptureReading Read(string text, DateTimeOffset now, LoomSettings settings, QuickTime? quick, Func<string, bool> claimsKey)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(settings);

        var line = text.ReplaceLineEndings("\n").Trim();
        var today = settings.Today(now);
        var quickTimes = QuickTimes(now, today, settings);

        var references = ReferenceForm().Matches(line).Where(r => !r.Groups["key"].Success || claimsKey(r.Value)).ToList();
        var keys = references.Where(r => r.Groups["key"].Success).Select(r => r.Value).ToHashSet(StringComparer.Ordinal);
        var clauses = Clauses(line, keys);

        // Times are read outside the clauses, whose text they belong to, and outside the references' numbers.
        var masked = line.ToCharArray();
        foreach (var (index, length) in clauses.Select(c => (c.Index, c.Length)).Concat(references.Select(r => (r.Index, r.Length))))
        {
            Array.Fill(masked, ' ', index, length);
        }

        // A line that sets up a meeting: its day and time are the meeting's, read outside its set-up words,
        // and the line itself reminds as one with no date.
        var setUp = SetUpForm().Match(new string(masked));
        if (setUp.Success)
        {
            Array.Fill(masked, ' ', setUp.Index, setUp.Length);
        }

        var typed = TimeIn(new string(masked), now, today, settings);
        var meeting = setUp.Success ? SetUpOf(line, setUp, new string(masked), now, today, settings) : null;

        DateTimeOffset? at;
        if (quick is { } picked)
        {
            at = quickTimes.FirstOrDefault(q => q.Quick == picked)?.At
                ?? throw new LoomCommandException($"{Label(picked)} is not offered now: pick another time. Nothing was changed.");
        }
        else
        {
            at = clauses.Count == 0 && meeting is null ? typed : null;
        }

        return new CaptureReading(
            line,
            at,
            [.. clauses.Select(c => c.Clause)],
            [.. references.Select(r => r.Value).Distinct(StringComparer.Ordinal)],
            quick is null && clauses.Count > 0 && typed is not null && meeting is null,
            quick,
            quickTimes)
        {
            SetUp = meeting,
        };
    }

    // What a line that sets up a meeting says of it: the person, the subject (the line without the set-up words, the person,
    // and every day and time it names), and the day and time it gives, a time alone being today's, or tomorrow's once past.
    private static MeetingSetUp SetUpOf(string line, Match setUp, string masked, DateTimeOffset now, DateOnly today, LoomSettings settings)
    {
        var person = setUp.Groups["who"].Value;
        var (day, time) = DayAndTime(masked, now, today, settings);

        var left = line.ToCharArray();
        Array.Fill(left, ' ', setUp.Index, setUp.Length);
        foreach (Match match in TimeForm().Matches(masked))
        {
            Array.Fill(left, ' ', match.Index, match.Length);
        }

        var subject = Spaces().Replace(new string(left), " ").Trim(SubjectEnds);
        return new MeetingSetUp(person, subject.Length > 0 ? subject : $"Meeting with {person}", day, time);
    }

    // What a subject is trimmed of at its ends.
    private static readonly char[] SubjectEnds = [' ', '.', ',', ';', ':', '!', '?', '-', '–', '—'];

    // The day and the time of day a line names, as TimeIn reads them, kept apart; hours from now are that instant's, in the
    // user's zone, to the minute.
    private static (DateOnly? Day, TimeOnly? Time) DayAndTime(string masked, DateTimeOffset now, DateOnly today, LoomSettings settings)
    {
        var (day, time, instant) = TimeParts(masked, now, today);
        if (instant is { } at)
        {
            var local = settings.InUserZone(at).DateTime;
            return (DateOnly.FromDateTime(local), new TimeOnly(local.Hour, local.Minute));
        }

        if (day is null && time is { } only)
        {
            return (settings.At(today, only) > now ? today : today.AddDays(1), only);
        }

        return (day, time);
    }

    /// <summary>
    /// The step saving <paramref name="reading"/> makes: one <c>remind</c> step whose description is
    /// the line, its references with what each resolved to, a watched trigger for each watched clause whose PR or work item
    /// resolved (a work item on the state preselected from its type's Completed category), a condition for every other
    /// clause, those of a lookup that failed included, and the time. With no trigger it is due at once, unless
    /// <paramref name="noReminder"/> or <see cref="NoDate.List"/> keep it on the list. The line's first meeting clause
    /// waits on the end of the meeting <paramref name="meeting"/> bound, if any; otherwise it is a condition, and
    /// the step keeps the person to look for when <paramref name="meeting"/> says loom looks later.
    /// </summary>
    /// <exception cref="LoomCommandException"><paramref name="noReminder"/> for a line that says when.</exception>
    internal static Step Step(
        CaptureReading reading,
        IReadOnlyDictionary<string, ResolvedReference> resolved,
        IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states,
        bool noReminder,
        NoDate noDate,
        LineMeeting? meeting = null)
    {
        var meetingClause = meeting is null ? null : reading.Clauses.FirstOrDefault(c => c.MeetingWith is not null);
        List<Trigger> triggers =
        [
            .. reading.Clauses.Select(c => ReferenceEquals(c, meetingClause) && meeting!.Bound is { } bound
                ? new MeetingTrigger(bound.Id, bound.Subject, bound.Start, bound.End, bound.With) { Condition = c.Text }
                : TriggerOf(c, resolved, states)),
        ];
        if (reading.At is { } at)
        {
            triggers.Add(new TimeTrigger(at));
        }

        if (noReminder && triggers.Count > 0)
        {
            throw new LoomCommandException("This line says when, so it reminds: \"No reminder\" is for a line with no date. Nothing was changed.");
        }

        // A line that sets up a meeting is a meeting to prepare; every other line is a reminder.
        return new Step(
            StepId.New(),
            reading.SetUp is null ? StepAction.Remind : StepAction.PrepareMeeting,
            reading.Text,
            [.. reading.References.Select(r => new StepReference(r, resolved.GetValueOrDefault(r)))],
            triggers,
            StepState.Pending,
            NoPrompt: triggers.Count == 0 && (noReminder || noDate == NoDate.List))
        {
            FindMeetingWith = meeting is { Bound: null, LooksLater: true } ? meeting.Person : null,
        };
    }

    /// <summary>
    /// False only for a step with no trigger that would be due at once while the user's setting asks for a date
    /// (<see cref="NoDate.Ask"/>).
    /// </summary>
    internal static bool Saveable(Step step, NoDate noDate) => step.Triggers.Count > 0 || step.NoPrompt || noDate != NoDate.Ask;

    /// <summary>
    /// What <paramref name="step"/> does, in words, its parts joined by "; ": what it waits on, in the order of the line,
    /// then its time, "reminds you" alone or "not before" after what it waits on; with neither, what a line with no date
    /// does; then that loom looks for the meeting a line waits on in the days ahead; then, when
    /// <paramref name="timeNotUsed"/>, that the time typed is not used; then, for a meeting to set up with a name that is no
    /// alias (<paramref name="notInPeople"/>), that the draft has no attendee until the person is added.
    /// </summary>
    internal static string Words(
        Step step, NoDate noDate, bool timeNotUsed, LoomSettings settings, string? notInPeople = null, IReadOnlySet<string>? deferredClauses = null)
    {
        List<string> parts =
        [
            .. step.Triggers.Where(t => t is not TimeTrigger).Select(t =>
                t is UserAssertedTrigger user && deferredClauses?.Contains(user.Text) == true ? user.Text : Waits(t, settings)),
        ];
        var waits = parts.Count > 0;
        parts.AddRange(step.Triggers.OfType<TimeTrigger>().Select(t => (waits ? "not before " : "reminds you ") + FlyoutBuilder.When(t.At, settings)));
        if (parts.Count == 0)
        {
            parts.Add(step.NoPrompt ? "no date: on your list"
                : noDate == NoDate.Ask ? $"no date: pick a time or {NoReminderLabel}"
                : "no date: in the next digest");
        }

        if (step.FindMeetingWith is { } person)
        {
            parts.Add($"loom looks for the meeting with {person} in the next {Meetings.ReadAhead.Days.ToString(CultureInfo.InvariantCulture)} days");
        }

        if (timeNotUsed)
        {
            parts.Add("the time typed is not used: pick a quick time to add one");
        }

        if (notInPeople is not null)
        {
            parts.Add($"{notInPeople} is not in People: add them to fill the attendee");
        }

        return string.Join("; ", parts);
    }

    /// <summary>
    /// What the box shows under the line: the words of <paramref name="step"/>, its links, the quick
    /// times with their labels and instants in words, whether Enter saves, and "No reminder" while a line with no date and
    /// no trigger needs one; for a line that waits on a meeting with someone, the meetings found with that
    /// person, best guess first, and the one bound; for a line that sets up a meeting, its Outlook draft with
    /// the attendee looked up among <paramref name="people"/>.
    /// </summary>
    internal static CapturePreview Preview(
        CaptureReading reading, Step step, LoomSettings settings, WebPages pages, IReadOnlyList<Person> people, LineMeeting? meeting,
        IReadOnlySet<string> deferred) =>
        new(
            PreviewWords(reading, step, settings, people, deferred),
            pages.Of(step),
            [.. reading.QuickTimes.Select(q => new CaptureQuickTime(q.Quick, Label(q.Quick), q.At, FlyoutBuilder.When(q.At, settings)))],
            reading.Quick,
            Saveable(step, settings.NoDate),
            settings.NoDate == NoDate.Ask && step.Triggers.Count == 0 ? NoReminderLabel : null)
        {
            Meetings = [.. (meeting?.Offered ?? []).Select(m => new CaptureMeeting(m.Id, m.Subject, m.Start, m.End, m.With, Meetings.When(m.Start, m.End, settings)))],
            Meeting = meeting?.Bound?.Id,
            Draft = reading.SetUp is { } setUp ? MeetingDrafts.Of(setUp, reading.Text, people, settings) : null,
        };

    private static string PreviewWords(
        CaptureReading reading, Step step, LoomSettings settings, IReadOnlyList<Person> people, IReadOnlySet<string> deferred)
    {
        var clauses = reading.Clauses.Where(c => c.Reference is { } reference && deferred.Contains(reference)).ToArray();
        var words = Words(step, settings.NoDate, reading.TimeNotUsed, settings, MeetingDrafts.NotInPeople(reading.SetUp, people),
            clauses.Select(c => c.Text).ToHashSet(StringComparer.Ordinal));
        var other = reading.References.Where(r => deferred.Contains(r) && !clauses.Any(c => string.Equals(c.Reference, r, StringComparison.Ordinal)));
        return string.Join("; ", other.Append(words));
    }

    // The quick times offered now, in the box's order: this afternoon only before 14:00.
    private static List<CaptureQuick> QuickTimes(DateTimeOffset now, DateOnly today, LoomSettings settings)
    {
        var afternoon = settings.At(today, new TimeOnly(14, 0));
        List<CaptureQuick> quick = afternoon > now ? [new(QuickTime.ThisAfternoon, afternoon)] : [];
        quick.Add(new(QuickTime.Tomorrow, settings.StartOfDayOn(today.AddDays(1))));
        quick.Add(new(QuickTime.Monday, settings.StartOfDayOn(Next(today, DayOfWeek.Monday))));
        quick.Add(new(QuickTime.InAWeek, settings.StartOfDayOn(today.AddDays(7))));
        return quick;
    }

    private static string Label(QuickTime quick) => quick switch
    {
        QuickTime.ThisAfternoon => "This afternoon",
        QuickTime.Tomorrow => "Tomorrow",
        QuickTime.Monday => "Monday",
        _ => "In a week",
    };

    private static string Waits(Trigger trigger, LoomSettings settings) => trigger switch
    {
        MeetingTrigger meeting =>
            $"→ \"{meeting.Subject}\", {Meetings.When(meeting.Start, meeting.End, settings)}: reminds you at {Meetings.Time(meeting.End, settings)}",
        PullRequestTrigger pr => $"when {pr.Reference.Display} is completed",
        WorkItemStateTrigger item => $"when {item.Reference.Display} reaches {item.State}",
        _ => $"condition: {((UserAssertedTrigger)trigger).Text}, asked in the digest",
    };

    // A watched clause whose PR or work item resolved waits on it, as the tracker resolved it (the kind is what it resolved
    // to); any other clause, and a work item with no state to preselect, is a condition with the clause's text.
    private static Trigger TriggerOf(
        CaptureClause clause,
        IReadOnlyDictionary<string, ResolvedReference> resolved,
        IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states)
    {
        if (clause.Reference is not { } text || !resolved.TryGetValue(text, out var found))
        {
            return new UserAssertedTrigger(clause.Text);
        }

        if (found.Kind == ReferenceKind.PullRequest)
        {
            return new PullRequestTrigger(found) { Condition = clause.Text };
        }

        return states.TryGetValue(found, out var typeStates) && WatchedItems.Preselected(typeStates) is { } state
            ? new WorkItemStateTrigger(found, state, [.. typeStates.Select(s => s.Name)]) { Condition = clause.Text }
            : new UserAssertedTrigger(clause.Text);
    }

    // Each clause, from the word that opens it to the next comma, semicolon or full stop, or the end; a clause with nothing
    // after its opening word is no clause.
    private static List<(int Index, int Length, CaptureClause Clause)> Clauses(string line, HashSet<string> claimedKeys)
    {
        List<(int, int, CaptureClause)> clauses = [];
        var from = 0;
        while (Opener().Match(line, from) is { Success: true } opener)
        {
            var end = ClauseEnd().Match(line, opener.Index + opener.Length) is { Success: true } stop ? stop.Index : line.Length;
            var text = line[opener.Index..end].TrimEnd();
            if (text.Length > opener.Length)
            {
                clauses.Add((opener.Index, text.Length, Watched().Match(text) is { Success: true } watched
                    && (!watched.Groups["key"].Success || claimedKeys.Contains(watched.Groups["ref"].Value))
                    ? new CaptureClause(text, watched.Groups["pr"].Success ? ReferenceKind.PullRequest : ReferenceKind.WorkItem, watched.Groups["ref"].Value)
                    : new CaptureClause(text) { MeetingWith = MeetingWith(text) }));
            }

            from = end;
        }

        return clauses;
    }

    // The first day and the first time of the masked line, combined; hours from now are an instant of their own.
    private static DateTimeOffset? TimeIn(string masked, DateTimeOffset now, DateOnly today, LoomSettings settings)
    {
        var (day, time, instant) = TimeParts(masked, now, today);
        if (instant is not null)
        {
            return instant;
        }

        if (day is { } d)
        {
            if (time is { } t)
            {
                return settings.At(d, t);
            }

            var start = settings.StartOfDayOn(d);
            return d == today && start <= now ? now : start;
        }

        if (time is { } only)
        {
            var at = settings.At(today, only);
            return at > now ? at : settings.At(today.AddDays(1), only);
        }

        return null;
    }

    // The first day, the first time and hours from now the masked line names, each read as typed.
    private static (DateOnly? Day, TimeOnly? Time, DateTimeOffset? Instant) TimeParts(string masked, DateTimeOffset now, DateOnly today)
    {
        DateOnly? day = null;
        TimeOnly? time = null;
        foreach (Match match in TimeForm().Matches(masked))
        {
            if (match.Groups["rel"].Success && Relative(match, now, today) is { } relative)
            {
                if (relative.Instant is { } instant)
                {
                    return (null, null, instant);
                }

                day ??= relative.Day;
            }
            else if (DayOf(match, today) is { } date)
            {
                day ??= date;
            }
            else if (TimeOf(match) is { } clock)
            {
                time ??= clock;
            }
        }

        return (day, time, null);
    }

    // tra/fra/in N hours, days, weeks or months: hours on the clock, the others on the calendar.
    private static (DateTimeOffset? Instant, DateOnly? Day)? Relative(Match match, DateTimeOffset now, DateOnly today)
    {
        var word = match.Groups["n"].Value;
        var n = char.IsAsciiDigit(word[0]) ? int.Parse(word, NumberStyles.None, CultureInfo.InvariantCulture) : 1;
        if (n == 0)
        {
            return null;
        }

        var unit = match.Groups["u"].Value.ToUpperInvariant();
        return unit[0] switch
        {
            'O' or 'H' => (now.AddHours(n), null),
            'G' or 'D' => (null, today.AddDays(n)),
            'S' or 'W' => (null, today.AddDays(7 * n)),
            _ => (null, today.AddMonths(n)),
        };
    }

    private static DateOnly? DayOf(Match match, DateOnly today)
    {
        if (match.Groups["today"].Success)
        {
            return today;
        }

        if (match.Groups["tomorrow"].Success)
        {
            return today.AddDays(1);
        }

        if (match.Groups["after2"].Success)
        {
            return today.AddDays(2);
        }

        if (match.Groups["wd"].Success)
        {
            return Next(today, Weekdays[Unaccented(match.Groups["wd"].Value)]);
        }

        foreach (var (d, m, y) in new[] { ("nd", "nm", "ny"), ("dd", "dm", "dy"), ("md", "mm", "my") })
        {
            if (match.Groups[d].Success)
            {
                var month = match.Groups[m].Value;
                return DateOf(
                    Number(match.Groups[d].Value),
                    char.IsAsciiDigit(month[0]) ? Number(month) : Months[month.ToLowerInvariant()],
                    match.Groups[y].Success ? Year(match.Groups[y].Value) : null,
                    today);
            }
        }

        return null;
    }

    // A date with its year, or the next such date: this year's from today on, else next year's. Not a date: null.
    private static DateOnly? DateOf(int day, int month, int? year, DateOnly today)
    {
        if (year is { } given)
        {
            return Valid(given, month, day);
        }

        return Valid(today.Year, month, day) is { } thisYear && thisYear >= today ? thisYear : Valid(today.Year + 1, month, day);
    }

    private static DateOnly? Valid(int year, int month, int day) =>
        month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;

    private static int Year(string text) => text.Length == 2 ? 2000 + Number(text) : Number(text);

    // alle/at H[:MM] [am|pm], H:MM or H.MM, H am|pm; hours 0 to 23, or 1 to 12 with am or pm; minutes 00 to 59.
    private static TimeOnly? TimeOf(Match match)
    {
        foreach (var (h, mi, ap) in new[] { ("ah", "ami", "aap"), ("ch", "cm", "cap"), ("ph", "pmi", "pap") })
        {
            if (match.Groups[h].Success)
            {
                var hour = Number(match.Groups[h].Value);
                var minute = match.Groups[mi].Success ? Number(match.Groups[mi].Value) : 0;
                if (match.Groups[ap].Success)
                {
                    if (hour is < 1 or > 12)
                    {
                        return null;
                    }

                    hour = hour % 12 + (match.Groups[ap].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
                }

                return hour <= 23 && minute <= 59 ? new TimeOnly(hour, minute) : null;
            }
        }

        return null;
    }

    // The next occurrence of a weekday, never today.
    private static DateOnly Next(DateOnly today, DayOfWeek weekday) =>
        today.AddDays(((int)weekday - (int)today.DayOfWeek + 6) % 7 + 1);

    private static int Number(string digits) => int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    // A weekday as written, lower case and without the accent of its last letter (lunedì, lunedí, lunedi).
    private static string Unaccented(string weekday)
    {
        var lower = weekday.ToLowerInvariant();
        return lower[^1] is 'ì' or 'í' ? lower[..^1] + "i" : lower;
    }

    // ---- The forms ----

    // A PR or a work item named by number: PR 123, PR #123, pull request 123, !123; work item 123,
    // WI 123, #123, AB#123, bug, task, user story, feature or epic 123.
    private const string ReferencePattern =
        """
        (?:(?<pr>(?:PR|pull\s+request)\s*\#?\s*[0-9]+|![0-9]+)
          |(?<wi>(?:work\s+item|WI|bug|task|user\s+story|feature|epic)\s*\#?\s*[0-9]+|AB\#[0-9]+|\#[0-9]+))
        """;

    private const string KeyPattern = @"(?<key>(?-i:[A-Z0-9]+-[1-9][0-9]*))";

    private const string OpenerPattern = @"non\s+appena|appena|quando|dopo\s+che|dopo|when|once|after(?!\s+tomorrow)";

    private const string MonthPattern =
        "gennaio|febbraio|marzo|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre"
        + "|january|february|march|april|may|june|july|august|september|october|november|december";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace;

    [GeneratedRegex(@"(?<![\p{L}\p{N}\#!])(?<ref>" + ReferencePattern + @")(?![\p{L}\p{N}])|(?<![\p{L}\p{N}/-])" + KeyPattern + @"(?!\p{Nd})", Options)]
    private static partial Regex ReferenceForm();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:" + OpenerPattern + @")(?![\p{L}\p{N}])", Options)]
    private static partial Regex Opener();

    // A clause ends at a comma, a semicolon, a question mark, a full stop before a space or the end, or an exclamation mark
    // that is not "!123", the way a PR is named.
    [GeneratedRegex(@"[,;?]|!(?![0-9])|\.(?=\s|$)", Options)]
    private static partial Regex ClauseEnd();

    // A line that sets up a meeting with one person:
    // a set-up verb, an article or none, a meeting, con or with and the person, one word of letters. Italian and English only,
    // as all of the capture reading.
    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:mettere|fissare|organizzare|prenotare|set\s+up|schedule|book)\s+(?:(?:un|una|uno|la|il|lo|a|an|the)\s+|l')?"
        + @"(?:riunione|call|meeting|sync)\s+(?:con|with)\s+(?<who>\p{L}+)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SetUpForm();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>
    /// The person a clause that waits on a meeting with someone names, as typed:
    /// <c>dopo</c> or <c>quando finisce</c>, an article or none, <c>riunione</c>, <c>call</c>, <c>meeting</c> or <c>sync</c>,
    /// <c>con</c> and one word; <c>after</c>, <c>the</c>, <c>my</c> or none, <c>meeting</c>, <c>call</c> or <c>sync</c>,
    /// <c>with</c> and one word; or <c>when</c>, the same, then <c>ends</c>. Null for any other clause.
    /// </summary>
    internal static string? MeetingWith(string clause) =>
        MeetingClause().Match(clause) is { Success: true } meeting ? meeting.Groups["who"].Value : null;

    // A clause that is exactly a reference and its completion word, with an optional article and verb.
    [GeneratedRegex(
        @"^(?:" + OpenerPattern + @")\s+(?:(?:la|il|lo|the)\s+|l')?(?<ref>" + ReferencePattern + "|" + KeyPattern + @")"
        + @"\s+(?:(?:è|e'|é|viene|is|gets|has\s+been)\s+)?(?:completat[ao]|mergiat[ao]|chius[ao]|done|completed|merged|closed)$",
        Options)]
    private static partial Regex Watched();

    // A clause that waits on a meeting with one person, who is one word starting with a letter and ends the clause.
    [GeneratedRegex(
        @"^(?:(?:dopo|quando\s+finisce)\s+(?:(?:la|il|lo)\s+|l')?(?:riunione|call|meeting|sync)\s+con\s+(?<who>\p{L}\S*)"
        + @"|after\s+(?:(?:the|my)\s+)?(?:meeting|call|sync)\s+with\s+(?<who>\p{L}\S*)"
        + @"|when\s+(?:(?:the|my)\s+)?(?:meeting|call|sync)\s+with\s+(?<who>\p{L}\S*)\s+ends)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetingClause();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:
            (?<after2>(?:the\s+)?day\s+after\s+tomorrow|dopodomani)
          | (?<today>oggi|today)
          | (?<tomorrow>domani|tomorrow)
          | (?<rel>(?:tra|fra|in)\s+(?<n>[0-9]{1,3}|un'|una|uno|un|an|a)\s*(?<u>ore|ora|giorni|giorno|settimane|settimana|mesi|mese|hours?|days?|weeks?|months?))
          | (?:(?:il|on|next|this)\s+)?(?<wd>luned[iìí]|marted[iìí]|mercoled[iìí]|gioved[iìí]|venerd[iìí]|sabato|domenica|monday|tuesday|wednesday|thursday|friday|saturday|sunday)(?:\s+prossim[oa])?
          | (?<nd>[0-9]{1,2})/(?<nm>[0-9]{1,2})(?:/(?<ny>[0-9]{4}|[0-9]{2}))?
          | (?<dd>[0-9]{1,2})(?:st|nd|rd|th)?\s+(?<dm>" + MonthPattern + @")(?:\s+(?<dy>[0-9]{4}))?
          | (?<mm>" + MonthPattern + @")\s+(?<md>[0-9]{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<my>[0-9]{4}))?
          | (?:alle(?:\s+ore)?|at)\s+(?<ah>[0-9]{1,2})(?:[:.](?<ami>[0-9]{2}))?(?:\s*(?<aap>am|pm))?
          | (?<ch>[0-9]{1,2})[:.](?<cm>[0-9]{2})(?:\s*(?<cap>am|pm))?
          | (?<ph>[0-9]{1,2})\s*(?<pap>am|pm)
        )(?![\p{L}\p{N}])",
        Options)]
    private static partial Regex TimeForm();
}

/// <summary>
/// What the calendar says of a line's first meeting clause: the person as typed,
/// the meetings with that person among today's events already read, best guess first, the one the line binds (the one
/// picked, or the best guess), whether loom reads the calendar for that person in the next poll, and the offer to remember a
/// name that is no alias yet.
/// </summary>
internal sealed record LineMeeting(string Person, IReadOnlyList<MeetingChoice> Offered, MeetingChoice? Bound, bool LooksLater, CaptureRemember? Remember);
