using System.Text.Json;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Linear;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The Linear issue feed's own rules, written once over the port both routes answer, faked at the level of its meaning: which issues are watched, what
/// moved, the baseline, an issue entering and leaving the set, the text and its context, the mentions, the failures and the
/// calls a poll carries. Which route answers, and how, is the routes' contract (<see cref="LinearAskerContract"/>). Each test
/// keeps the watermarks the feed answers and hands them back, as the core does.
/// </summary>
/// <remarks>
/// The invented workspace <c>example</c>, read as the user Dario (<c>dario@example.com</c>, username <c>dario</c>):
/// <c>ABC-12</c> "Split the export job", assigned to Dario, created by Anna, the oldest change of the set (6 December 11:00);
/// <c>ABC-17</c> "Tune the export alerts", assigned to Dario; <c>ABC-14</c> "Rotate the export keys", created by Dario and
/// assigned to Anna; <c>ABC-15</c> "Archive the old exports", assigned to Dario and done; <c>OPS-3</c> "Move the runners",
/// Luca's, which a plan references. The user's zone is +01:00.
/// </remarks>
public sealed class LinearIssueFeedTests
{
    private const string Workspace = "example";
    private const string AnnaId = "0d1a0000-0000-4000-8000-0000000000a1";
    private const string LucaId = "0d1a0000-0000-4000-8000-0000000000c1";
    private const string Anna = "anna@example.com";
    private const string Luca = "luca@example.com";
    private const string Export = "5e6f7a8b-0000-4000-8000-000000000012";
    private const string Keys = "5e6f7a8b-0000-4000-8000-000000000014";
    private const string Archive = "5e6f7a8b-0000-4000-8000-000000000015";
    private const string Alerts = "5e6f7a8b-0000-4000-8000-000000000017";
    private const string Runbook = "5e6f7a8b-0000-4000-8000-000000000018";
    private const string Runners = "5e6f7a8b-0000-4000-8000-000000000103";

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly ProviderCall Run =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 21, 13900, 5100, 71, 0.009);

    private readonly FakeTimeProvider _time = new(At(8, 12, 0));
    private readonly FakeLinearAsker _linear = new();
    private readonly Dictionary<SourceKey, Watermark> _marks = [];
    private readonly LinearIssueFeed _feed;

    public LinearIssueFeedTests()
    {
        var me = _linear.Me.Id;
        _linear
            .HasRow(
                Row(Export, "ABC-12", "Split the export job", "Move the export to a queue.", "In Progress", "started", me, AnnaId, At(6, 11, 0)),
                Comment("c-0005", LucaId, Luca, At(5, 9, 0), "The queue is provisioned."))
            .HasRow(Row(Alerts, "ABC-17", "Tune the export alerts", "Lower the alert threshold.", "Todo", "unstarted", me, LucaId, At(7, 10, 0)))
            .HasRow(Row(Keys, "ABC-14", "Rotate the export keys", "Rotate the keys before the audit.", "Todo", "unstarted", AnnaId, me, At(7, 9, 0)))
            .HasRow(Row(Archive, "ABC-15", "Archive the old exports", null, "Done", "completed", me, me, At(7, 17, 0)))
            .HasRow(Row(Runners, "OPS-3", "Move the runners", "Move the runners to the new pool.", "In Progress", "started", LucaId, LucaId, At(5, 15, 0)));
        _feed = new LinearWorkTracker(Workspace, _linear).CreateIssueFeed(Zone, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static SourceKey Key(string uuid) => new($"linear-issue:{Workspace}/{uuid}");

    private static LinearIssueRow Row(
        string uuid, string identifier, string title, string? description, string state, string type, string? assignee, string? creator, DateTimeOffset updated) =>
        new(uuid, identifier, title, description, state, type, assignee, creator, updated, null);

    private static LinearComment Comment(string id, string authorId, string author, DateTimeOffset at, string body, string? quoted = null, string? parent = null) =>
        new(id, body, at, authorId, author, parent, quoted);

    private static ResolvedReference Reference(string uuid, string display, string title, string tracker = "linear:" + Workspace) =>
        new(tracker, ReferenceKind.WorkItem, JsonSerializer.Serialize(new { uuid }), display, title);

    private static readonly ResolvedReference RunnersPlan = Reference(Runners, "OPS-3", "Move the runners");

    private async Task<FeedPoll> BaselineAsync(params ResolvedReference[] references) => Commit(await _feed.BaselineAsync(references, Ct));

    private async Task<FeedPoll> PollAsync(params ResolvedReference[] references) =>
        Commit(await _feed.PollAsync(new Dictionary<SourceKey, Watermark>(_marks), references, Ct));

    private FeedPoll Commit(FeedPoll poll)
    {
        foreach (var source in poll.Sources)
        {
            if (source.Watermark is { } watermark)
            {
                _marks[source.Source] = watermark;
            }
        }

        return poll;
    }

    private static SourceExcerpt OneExcerpt(FeedPoll poll, string uuid) =>
        Assert.Single(Assert.Single(poll.Sources, s => s.Source == Key(uuid)).Excerpts);

    private static IReadOnlyList<SourceExcerpt> Excerpts(FeedPoll poll, string uuid) =>
        [.. poll.Sources.Where(s => s.Source == Key(uuid)).SelectMany(s => s.Excerpts)];

    private IReadOnlyList<string> CommentQuestions => [.. _linear.Asked.Where(a => a.StartsWith("comments ", StringComparison.Ordinal))];

    // The last question for the set: the instant the lists were asked from, and the issues asked by uuid.
    private (string After, string[] Uuids) LastSetQuestion()
    {
        var asked = _linear.Asked.Last(a => a.StartsWith("set ", StringComparison.Ordinal));
        var parts = asked.Split(' ');
        var uuids = parts[2]["uuids=".Length..];
        return (parts[1]["after=".Length..], uuids.Length == 0 ? [] : uuids.Split(','));
    }

    // ---- Names ----

    [Fact]
    public void The_feed_is_named_after_the_workspace_and_a_source_s_page_and_folder_follow_from_its_key_and_context()
    {
        Assert.Equal(("linear-issues:example", "Linear issues of example"), (_feed.Name.Value, _feed.DisplayName));
        Assert.Equal($"https://linear.app/example/issue/{Export}", _feed.WebUrl(Key(Export)));
        Assert.Equal("example/ABC", _feed.Folder(Key(Export), "Issue ABC-12 'Split the export job' (In Progress), the user (dario@example.com) is the assignee"));
        Assert.Null(_feed.WebUrl(new SourceKey("github-issue:example-gh/bar/2")));
        Assert.Null(_feed.Folder(new SourceKey("linear-issue:other/" + Export), "Issue ABC-12 'Split the export job' (In Progress)"));
    }

    // ---- Baseline ----

    [Fact]
    public async Task The_baseline_places_every_issue_of_the_set_and_every_referenced_one_with_no_excerpt_and_asks_no_comment()
    {
        var baseline = await BaselineAsync(RunnersPlan);

        Assert.Null(baseline.Failure);
        Assert.Equal(
            new[] { Export, Keys, Archive, Alerts, Runners }.Select(Key).OrderBy(k => k.Value, StringComparer.Ordinal),
            baseline.Sources.Select(s => s.Source).OrderBy(k => k.Value, StringComparer.Ordinal));
        Assert.All(baseline.Sources, s => Assert.Empty(s.Excerpts));
        Assert.All(baseline.Sources, s => Assert.NotNull(s.Watermark));
        Assert.Equal("Linear issue ABC-12", Assert.Single(baseline.Sources, s => s.Source == Key(Export)).DisplayName);
        Assert.Equal([$"set after=none uuids={Runners}"], _linear.Asked);
    }

    // ---- What moved ----

    [Fact]
    public async Task An_issue_whose_last_change_did_not_move_is_absent_and_costs_no_comment_read()
    {
        await BaselineAsync(RunnersPlan);

        var poll = await PollAsync(RunnersPlan);

        Assert.Null(poll.Failure);
        Assert.All(poll.Sources, s => Assert.Empty(s.Excerpts));
        Assert.Empty(CommentQuestions);
    }

    // The lists are asked from the oldest last change of an issue of the set that is not read by uuid
    // anyway; the issues at that instant are read by uuid with the referenced ones, since their absence from the lists would
    // not tell whether they left.
    [Fact]
    public async Task The_lists_are_asked_from_the_oldest_last_change_of_the_set_and_the_issue_at_that_instant_is_asked_by_uuid()
    {
        await BaselineAsync(RunnersPlan);

        await PollAsync(RunnersPlan);

        var (after, uuids) = LastSetQuestion();
        Assert.Equal("2026-12-06T11:00:00.0000000+00:00", after);
        Assert.Equal([Export, Runners], uuids.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_new_comment_on_an_issue_of_the_set_is_sent_after_the_earlier_comments_in_the_user_s_zone_without_the_unchanged_description()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0101", AnnaId, Anna, At(8, 8, 0), "Can the queue take the nightly volume?"));

        var poll = await PollAsync();

        var excerpt = OneExcerpt(poll, Export);
        Assert.Equal(
            "[2026-12-05 10:00 +01:00] luca@example.com: The queue is provisioned.\n"
            + "[2026-12-08 09:00 +01:00] anna@example.com: Can the queue take the nightly volume?",
            excerpt.Text);
        Assert.Equal(SourceKind.WorkItem, excerpt.Kind);
        Assert.Equal("Issue ABC-12 'Split the export job' (In Progress), the user (dario@example.com) is the assignee", excerpt.Context);
        Assert.Null(excerpt.Origin);
        Assert.Equal(Reference(Export, "ABC-12", "Split the export job"), excerpt.Item);
        Assert.Equal(At(8, 8, 0), excerpt.Timestamp);
        Assert.Equal(TimeSpan.FromHours(1), excerpt.Timestamp.Offset);
        Assert.Equal([$"comments of={Export} issues="], CommentQuestions);
    }

    [Fact]
    public async Task An_issue_entering_the_set_is_read_from_its_start_its_description_first_then_every_comment()
    {
        await BaselineAsync();
        _linear.HasRow(
            Row(Runbook, "ABC-18", "Document the export queue", "Write the runbook for the queue.", "Todo", "unstarted", _linear.Me.Id, AnnaId, At(8, 10, 0)),
            Comment("c-0102", AnnaId, Anna, At(8, 9, 30), "The template is in the wiki."));

        var poll = await PollAsync();

        var read = Assert.Single(poll.Sources, s => s.Source == Key(Runbook));
        Assert.Equal("Linear issue ABC-18", read.DisplayName);
        var excerpt = Assert.Single(read.Excerpts);
        Assert.Equal(
            "Description of the work item:\nWrite the runbook for the queue.\n\n[2026-12-08 10:30 +01:00] anna@example.com: The template is in the wiki.",
            excerpt.Text);
        Assert.Equal("Issue ABC-18 'Document the export queue' (Todo), the user (dario@example.com) is the assignee", excerpt.Context);
    }

    [Fact]
    public async Task A_changed_description_is_sent_again_with_the_user_named_as_the_creator()
    {
        await BaselineAsync();
        _linear.Change(Keys, r => r with { Description = "Rotate the keys before the audit on 15 December." }, At(8, 10, 0));

        var poll = await PollAsync();

        var excerpt = OneExcerpt(poll, Keys);
        Assert.Equal("Description of the work item:\nRotate the keys before the audit on 15 December.", excerpt.Text);
        Assert.Equal("Issue ABC-14 'Rotate the export keys' (Todo), the user (dario@example.com) is the creator", excerpt.Context);
    }

    // On the connector route every moved issue's comments are one run, so the feed asks them in one question.
    [Fact]
    public async Task The_comments_of_every_moved_issue_are_asked_in_one_question()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0103", AnnaId, Anna, At(8, 8, 0), "Can the queue take the nightly volume?"));
        _linear.Comments(Alerts, Comment("c-0104", LucaId, Luca, At(8, 8, 30), "The threshold is now 5%."));

        var poll = await PollAsync();

        Assert.Single(Excerpts(poll, Export));
        Assert.Single(Excerpts(poll, Alerts));
        var asked = Assert.Single(CommentQuestions);
        Assert.Contains(Export, asked, StringComparison.Ordinal);
        Assert.Contains(Alerts, asked, StringComparison.Ordinal);
    }

    // An inline comment is a comment, led by the passage of the description it is written on.
    [Fact]
    public async Task An_inline_comment_is_written_with_the_passage_it_quotes()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0105", AnnaId, Anna, At(8, 8, 0), "Which queue?", quoted: "Move the export to a queue."));

        var poll = await PollAsync();

        Assert.EndsWith("[2026-12-08 09:00 +01:00] anna@example.com: (on \"Move the export to a queue.\") Which queue?", OneExcerpt(poll, Export).Text, StringComparison.Ordinal);
    }

    // The user's comments are told by the user's id, and named as the context names the user, whatever
    // name Linear gives beside them.
    [Fact]
    public async Task The_user_s_own_comment_is_told_by_the_user_s_id_named_as_the_context_names_the_user_and_given_for_the_copy_check()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0106", _linear.Me.Id, "Dario Conti", At(8, 9, 0), "I will load-test it on Thursday.", parent: "c-0005"));

        var poll = await PollAsync();

        var excerpt = OneExcerpt(poll, Export);
        Assert.EndsWith("[2026-12-08 10:00 +01:00] dario@example.com: I will load-test it on Thursday.", excerpt.Text, StringComparison.Ordinal);
        Assert.Equal(["I will load-test it on Thursday."], excerpt.UserComments);
        Assert.Empty(excerpt.Mentions ?? []);
    }

    // ---- Mentions ----

    [Fact]
    public async Task A_new_comment_by_someone_else_linking_the_user_s_profile_is_a_mention_of_the_user()
    {
        await BaselineAsync();
        const string body = "[@dario](https://linear.app/example/profiles/dario) can the queue take the nightly volume?";
        _linear.Comments(Export, Comment("c-0107", AnnaId, Anna, At(8, 8, 0), body));

        var poll = await PollAsync();

        var mention = Assert.Single(OneExcerpt(poll, Export).Mentions ?? []);
        Assert.Equal(new ReportedMention("comment/c-0107", Anna, At(8, 8, 0), body), mention);
    }

    [Fact]
    public async Task A_bare_link_to_the_user_s_profile_that_ends_a_sentence_is_a_mention_of_the_user()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0109", AnnaId, Anna, At(8, 8, 0), "The owner is https://linear.app/example/profiles/dario."));

        var poll = await PollAsync();

        Assert.Single(OneExcerpt(poll, Export).Mentions ?? []);
    }

    [Theory]
    [InlineData(false, "Please ask [@dario](https://linear.app/example/profiles/darioc) about it.")]
    // Linear usernames can hold a dot, so a longer name after one is another person.
    [InlineData(false, "Please ask [@dario.rossi](https://linear.app/example/profiles/dario.rossi) about it.")]
    [InlineData(false, "Please ask [@dario](https://linear.app/other/profiles/dario) about it.")]
    [InlineData(false, "Please ask Dario about it.")]
    [InlineData(false, "Please ask @dario about it.")]
    [InlineData(true, "Note to self, as [@dario](https://linear.app/example/profiles/dario): check the volume.")]
    public async Task A_comment_that_links_no_profile_of_the_user_or_that_the_user_wrote_is_no_mention(bool byTheUser, string body)
    {
        await BaselineAsync();
        _linear.Comments(Export, byTheUser
            ? Comment("c-0108", _linear.Me.Id, "Dario Conti", At(8, 8, 0), body)
            : Comment("c-0108", AnnaId, Anna, At(8, 8, 0), body));

        var poll = await PollAsync();

        Assert.Empty(OneExcerpt(poll, Export).Mentions ?? []);
    }

    [Fact]
    public async Task A_mention_already_read_is_not_reported_again_when_it_comes_back_as_context()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0109", AnnaId, Anna, At(8, 8, 0), "[@dario](https://linear.app/example/profiles/dario) please check."));
        await PollAsync();
        _linear.Comments(Export, Comment("c-0110", LucaId, Luca, At(8, 10, 0), "Checked on my side."));

        var poll = await PollAsync();

        var excerpt = OneExcerpt(poll, Export);
        Assert.Contains("please check.", excerpt.Text, StringComparison.Ordinal);
        Assert.Empty(excerpt.Mentions ?? []);
    }

    // ---- Leaving and the issues outside the set ----

    [Fact]
    public async Task An_issue_that_is_done_is_read_once_more_then_left_and_not_read_again()
    {
        await BaselineAsync();
        _linear.Change(Alerts, r => r with { State = "Done", StateType = "completed" }, At(8, 10, 0));
        _linear.Comments(Alerts, Comment("c-0111", LucaId, Luca, At(8, 10, 5), "Closing, the threshold is lowered."));

        var last = await PollAsync();
        _linear.Comments(Alerts, Comment("c-0112", LucaId, Luca, At(8, 11, 0), "Reopen if it fires again."));
        var after = await PollAsync();

        Assert.Equal("Issue ABC-17 'Tune the export alerts' (Done), the user (dario@example.com) is the assignee", OneExcerpt(last, Alerts).Context);
        Assert.Empty(Excerpts(after, Alerts));
        Assert.DoesNotContain(CommentQuestions.Skip(1), q => q.Contains(Alerts, StringComparison.Ordinal));
    }

    // An issue absent from the lists whose last change is after the lists' instant would have been
    // listed had it still been the user's; it is read once more by uuid with its comments, then left.
    [Fact]
    public async Task An_issue_no_longer_assigned_to_the_user_is_read_once_more_by_uuid_then_left()
    {
        await BaselineAsync();
        _linear.Change(Alerts, r => r with { AssigneeId = LucaId }, At(8, 10, 0));
        _linear.Comments(Alerts, Comment("c-0113", AnnaId, Anna, At(8, 10, 5), "Luca takes this over."));

        var last = await PollAsync();
        _linear.Comments(Alerts, Comment("c-0114", LucaId, Luca, At(8, 11, 0), "On it."));
        var after = await PollAsync();

        var excerpt = OneExcerpt(last, Alerts);
        Assert.Equal("Issue ABC-17 'Tune the export alerts' (Todo), the user (dario@example.com) no longer follows it", excerpt.Context);
        Assert.Contains("Luca takes this over.", excerpt.Text, StringComparison.Ordinal);
        Assert.Equal($"comments of={Alerts} issues={Alerts}", Assert.Single(CommentQuestions));
        Assert.Empty(Excerpts(after, Alerts));
    }

    [Fact]
    public async Task The_oldest_issue_leaving_is_seen_through_its_read_by_uuid_and_the_lists_then_start_from_the_next_oldest()
    {
        await BaselineAsync();
        _linear.Change(Export, r => r with { AssigneeId = LucaId }, At(8, 10, 0));
        _linear.Comments(Export, Comment("c-0115", AnnaId, Anna, At(8, 10, 5), "Luca takes the export over."));

        var last = await PollAsync();
        await PollAsync();

        Assert.Equal("Issue ABC-12 'Split the export job' (In Progress), the user (dario@example.com) no longer follows it", OneExcerpt(last, Export).Context);
        Assert.Equal("2026-12-07T09:00:00.0000000+00:00", LastSetQuestion().After);
    }

    [Fact]
    public async Task A_done_issue_of_the_user_is_not_watched_and_its_comments_are_not_read()
    {
        await BaselineAsync();
        _linear.Comments(Archive, Comment("c-0116", AnnaId, Anna, At(8, 9, 0), "Can you also archive November?"));

        var poll = await PollAsync();

        Assert.Empty(Excerpts(poll, Archive));
        Assert.DoesNotContain(CommentQuestions, q => q.Contains(Archive, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_issue_a_plan_references_is_read_whatever_its_state_and_only_this_workspace_s_references_are_asked()
    {
        var otherWorkspace = Reference("5e6f7a8b-0000-4000-8000-000000000999", "XYZ-9", "Another workspace's issue", tracker: "linear:other");
        var gitHub = new ResolvedReference("github:example-gh", ReferenceKind.WorkItem, """{"owner":"example-gh","repository":"bar","number":2}""", "bar#2", "An issue");
        await BaselineAsync(RunnersPlan, otherWorkspace, gitHub);
        _linear.Change(Runners, r => r with { State = "Done", StateType = "completed" }, At(8, 9, 0));
        _linear.Comments(Runners, Comment("c-0117", LucaId, Luca, At(8, 9, 5), "The runners are on the new pool."));

        var poll = await PollAsync(RunnersPlan, otherWorkspace, gitHub);

        Assert.Equal("Issue OPS-3 'Move the runners' (Done), a plan of the user (dario@example.com) references it", OneExcerpt(poll, Runners).Context);
        Assert.All(_linear.Asked.Where(a => a.StartsWith("set ", StringComparison.Ordinal)),
            a => Assert.DoesNotContain("000000000999", a, StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_only_a_plan_s_reference_watched_the_lists_still_start_from_the_newest_read_position_not_from_the_start()
    {
        _linear.Change(Export, r => r with { AssigneeId = LucaId, CreatorId = AnnaId }, At(4, 9, 0));
        _linear.Change(Alerts, r => r with { AssigneeId = LucaId, CreatorId = LucaId }, At(4, 9, 0));
        _linear.Change(Keys, r => r with { AssigneeId = AnnaId, CreatorId = AnnaId }, At(4, 9, 0));
        _linear.Change(Archive, r => r with { AssigneeId = AnnaId, CreatorId = AnnaId }, At(4, 9, 0));
        await BaselineAsync(RunnersPlan);

        await PollAsync(RunnersPlan);

        // The reference is read by uuid anyway; asked with no cutoff, the lists would bring every issue of the user at each poll.
        Assert.Equal("2026-12-05T15:00:00.0000000+00:00", LastSetQuestion().After);
    }

    [Fact]
    public async Task A_referenced_issue_linear_no_longer_has_is_left_with_no_excerpt_and_no_failure_then_not_reported_again()
    {
        await BaselineAsync(RunnersPlan);
        _linear.Deletes(Runners);

        var gone = await PollAsync(RunnersPlan);
        var after = await PollAsync(RunnersPlan);

        var read = Assert.Single(gone.Sources, s => s.Source == Key(Runners));
        Assert.Equal((null, 0), (read.Failure, read.Excerpts.Count));
        Assert.NotNull(read.Watermark);
        Assert.DoesNotContain(after.Sources, s => s.Source == Key(Runners));
    }

    // ---- Failures ----

    [Theory]
    [InlineData(SourceFailureKind.Unreachable)]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task The_set_s_question_failing_fails_the_whole_feed_with_its_kind_and_the_calls_it_cost(SourceFailureKind kind)
    {
        await BaselineAsync();
        _linear.CallsPerAnswer = [Run];
        _linear.Failing = new SourceFailure(kind, "Linear could not be asked.");

        var poll = await PollAsync();

        Assert.Equal(kind, poll.Failure?.Kind);
        Assert.Empty(poll.Sources);
        Assert.Equal([Run], poll.Calls);
    }

    [Fact]
    public async Task The_comments_question_failing_fails_each_moved_issue_alone_and_the_next_poll_reads_them()
    {
        await BaselineAsync();
        _linear.Comments(Export, Comment("c-0118", AnnaId, Anna, At(8, 8, 0), "Can the queue take the nightly volume?"));
        _linear.Comments(Alerts, Comment("c-0119", LucaId, Luca, At(8, 8, 30), "The threshold is now 5%."));
        _linear.CommentsFailing = new SourceFailure(SourceFailureKind.Unreachable, "Linear could not be asked.");

        var failed = await PollAsync();
        _linear.CommentsFailing = null;
        var next = await PollAsync();

        Assert.Null(failed.Failure);
        Assert.Equal(
            new[] { (Key(Alerts), SourceFailureKind.Unreachable), (Key(Export), SourceFailureKind.Unreachable) }.OrderBy(s => s.Item1.Value, StringComparer.Ordinal),
            failed.Sources.Select(s => (s.Source, s.Failure!.Kind)).OrderBy(s => s.Source.Value, StringComparer.Ordinal));
        Assert.Single(Excerpts(next, Export));
        Assert.Single(Excerpts(next, Alerts));
    }

    [Fact]
    public async Task A_read_position_loom_did_not_write_fails_that_issue_alone()
    {
        await BaselineAsync();
        _marks[Key(Export)] = new Watermark("not a read position of loom's");
        _linear.Comments(Alerts, Comment("c-0120", LucaId, Luca, At(8, 8, 30), "The threshold is now 5%."));

        var poll = await PollAsync();

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Assert.Single(poll.Sources, s => s.Source == Key(Export)).Failure?.Kind);
        Assert.Single(Excerpts(poll, Alerts));
    }

    // ---- Cost ----

    [Fact]
    public async Task Each_read_carries_the_calls_of_its_questions_the_baseline_and_a_quiet_poll_one_a_poll_with_a_moved_issue_two()
    {
        _linear.CallsPerAnswer = [Run];

        var baseline = await BaselineAsync();
        var quiet = await PollAsync();
        _linear.Comments(Export, Comment("c-0121", AnnaId, Anna, At(8, 8, 0), "Can the queue take the nightly volume?"));
        var moved = await PollAsync();

        Assert.Equal([Run], baseline.Calls);
        Assert.Equal([Run], quiet.Calls);
        Assert.Equal([Run, Run], moved.Calls);
    }
}
