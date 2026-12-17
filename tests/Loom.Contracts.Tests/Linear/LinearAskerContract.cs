using Loom.Core.Intake;
using Loom.Sources.Linear;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The one contract of the small port both Linear routes answer: the teams, an
/// issue by identifier, a team's states, and the watched issues with their state history. It runs once per route, over that
/// route's fixtures, and both routes' fixtures describe the same invented workspace, so the same answers are expected of
/// both: the connector route over streams written by hand in the shape of the connector's answers, the key route
/// over GraphQL bodies written from Linear's documentation. What differs, the calls each answer costs and how a route asks,
/// is in each route's own class.
/// </summary>
/// <remarks>
/// The invented workspace <c>example</c>: teams <c>ABC</c> (Platform) and <c>OPS</c> (Operations); issue <c>ABC-12</c> "Split
/// the export job", In Review, entered Backlog, Todo, In Progress and In Review on 1 to 4 December; issue <c>ABC-14</c>
/// "Rotate the export keys", Done since 5 December; and a uuid Linear does not have.
/// The feed's cases read the same workspace a few days later, as the user
/// Dario: <c>ABC-12</c> In Progress, assigned to Dario and created by Anna, with three comments (Anna's question, Anna's inline
/// comment on the description, Dario's reply to the question); <c>ABC-14</c> Todo, created by Dario and assigned to Anna;
/// <c>ABC-15</c> "Archive the old exports", Done, assigned to Dario. Both routes' fixtures are written by hand: the connector's
/// in the shapes of the connector's answers, the key route's
/// from Linear's published schema.
/// </remarks>
public abstract class LinearAskerContract
{
    protected const string TeamAbc = "7a1b2c3d-0000-4000-8000-00000000a001";
    protected const string TeamOps = "7a1b2c3d-0000-4000-8000-00000000a002";
    protected const string Uuid12 = "5e6f7a8b-0000-4000-8000-000000000012";
    protected const string Uuid14 = "5e6f7a8b-0000-4000-8000-000000000014";
    protected const string Uuid99 = "5e6f7a8b-0000-4000-8000-000000000099";
    protected const string Url12 = "https://linear.example.com/example/issue/ABC-12/split-the-export-job";
    protected const string Uuid15 = "5e6f7a8b-0000-4000-8000-000000000015";
    protected const string UserDario = "0d1a0000-0000-4000-8000-0000000000d1";
    protected const string UserAnna = "0d1a0000-0000-4000-8000-0000000000a1";
    protected const string Comment1 = "3c0e0000-0000-4000-8000-000000000001";
    protected const string Comment2 = "3c0e0000-0000-4000-8000-000000000002";
    protected const string Comment3 = "3c0e0000-0000-4000-8000-000000000003";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The calls one answer of this route costs: one Claude Code run on the connector, none over GraphQL.</summary>
    protected abstract int CallsPerAnswer { get; }

    /// <summary>The route's asker, answering <paramref name="question"/> from the route's fixtures.</summary>
    protected abstract ILinearAsker Asker(LinearQuestion question);

    /// <summary>The route's asker without its means: no key in <c>secrets.json</c>, or no Linear connector in Claude Code.</summary>
    protected abstract ILinearAsker AskerWithoutItsMeans();

    /// <summary>Asserts that the asker without its means reached nothing beyond what tells the means are missing.</summary>
    protected abstract void AssertNothingAskedOfLinear();

    [Fact]
    public async Task The_workspaces_teams_are_answered_each_with_its_id_key_and_name()
    {
        var answer = await Asker(LinearQuestion.Teams).TeamsAsync(Ct);

        Assert.Null(answer.Failure);
        Assert.Equal([new LinearTeam(TeamAbc, "ABC", "Platform"), new LinearTeam(TeamOps, "OPS", "Operations")], answer.Value);
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task An_issue_asked_by_its_identifier_is_answered_with_its_uuid_identifier_title_page_team_and_state_now()
    {
        var answer = await Asker(LinearQuestion.Issue).IssueAsync("ABC-12", Ct);

        Assert.Null(answer.Failure);
        Assert.Equal(new LinearIssue(Uuid12, "ABC-12", "Split the export job", Url12, TeamAbc, "In Review", "started", null), answer.Value);
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task An_identifier_linear_does_not_have_is_answered_with_no_issue_and_no_failure()
    {
        var answer = await Asker(LinearQuestion.IssueNotFound).IssueAsync("ABC-99", Ct);

        Assert.Equal((null, null), (answer.Value, answer.Failure));
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task A_teams_states_are_answered_each_with_its_id_name_and_type_in_the_order_linear_lists_them()
    {
        var answer = await Asker(LinearQuestion.States).StatesAsync(TeamAbc, Ct);

        Assert.Null(answer.Failure);
        Assert.Equal(
            [
                ("In Review", "started"), ("Todo", "unstarted"), ("Canceled", "canceled"), ("Done", "completed"),
                ("Duplicate", "duplicate"), ("Backlog", "backlog"), ("In Progress", "started"),
            ],
            answer.Value!.Select(s => (s.Name, s.Type)));
        Assert.All(answer.Value!, s => Assert.True(Guid.TryParse(s.Id, out _)));
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task The_watched_issues_are_answered_one_per_uuid_in_the_order_asked_with_their_state_history_oldest_first_and_one_linear_lacks_as_not_found()
    {
        var answer = await Asker(LinearQuestion.Watched).IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Null(answer.Failure);
        Assert.Equal([Uuid12, Uuid99, Uuid14], answer.Value!.Select(r => r.Uuid));
        var (export, missing, keys) = (answer.Value![0], answer.Value[1], answer.Value[2]);
        Assert.Equal(("ABC-12", "In Review", "started", (DateTimeOffset?)null), (export.Issue!.Identifier, export.Issue.State, export.Issue.StateType, export.Issue.ArchivedAt));
        Assert.Equal(
            [
                new LinearHistoryEntry("Backlog", "backlog", At(1, 9, 0)),
                new LinearHistoryEntry("Todo", "unstarted", At(2, 9, 0)),
                new LinearHistoryEntry("In Progress", "started", At(3, 10, 0)),
                new LinearHistoryEntry("In Review", "started", At(4, 15, 30)),
            ],
            export.History);
        Assert.Equal((null, 0), (missing.Issue, missing.History.Count));
        Assert.Equal(("ABC-14", "Done", "completed"), (keys.Issue!.Identifier, keys.Issue.State, keys.Issue.StateType));
        Assert.Equal(
            [new LinearHistoryEntry("Todo", "unstarted", At(1, 9, 0)), new LinearHistoryEntry("Done", "completed", At(5, 11, 0))],
            keys.History);
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    // The route set and its means missing is "not available", at once and asking nothing, with
    // words that say what to do.
    [Fact]
    public async Task Without_its_means_every_question_answers_not_available_saying_what_to_do_and_asks_linear_nothing()
    {
        var asker = AskerWithoutItsMeans();

        SourceFailure?[] failures =
        [
            (await asker.TeamsAsync(Ct)).Failure,
            (await asker.IssueAsync("ABC-12", Ct)).Failure,
            (await asker.StatesAsync(TeamAbc, Ct)).Failure,
            (await asker.IssuesAsync([Uuid12], Ct)).Failure,
        ];

        Assert.All(failures, f => Assert.Equal(SourceFailureKind.NotAvailable, f?.Kind));
        Assert.All(failures, f => Assert.Contains("Linear", f!.Detail, StringComparison.Ordinal));
        AssertNothingAskedOfLinear();
    }

    // ---- The feed's questions ----

    private static readonly LinearIssueRow Row12 = new(
        Uuid12, "ABC-12", "Split the export job", "Move the export to a queue.\n\nKeep the nightly run until the queue is live.",
        "In Progress", "started", UserDario, UserAnna, At(8, 9, 15), null);

    private static readonly LinearIssueRow Row14 = new(
        Uuid14, "ABC-14", "Rotate the export keys", "Rotate the keys before the audit.", "Todo", "unstarted", UserAnna, UserDario, At(6, 11, 0), null);

    private static readonly LinearIssueRow Row15 = new(
        Uuid15, "ABC-15", "Archive the old exports", null, "Done", "completed", UserDario, UserDario, At(7, 17, 0), null);

    private static readonly LinearComment Question = new(
        Comment1, "Can the queue take the nightly volume?", At(8, 8, 0), UserAnna, "anna@example.com", null, null);

    private static readonly LinearComment Inline = new(
        Comment3, "Until which date?", At(8, 8, 30), UserAnna, "anna@example.com", null, "Keep the nightly run until the queue is live.");

    private static readonly LinearComment Reply = new(
        Comment2, "I will load-test it on Thursday.", At(8, 9, 15), UserDario, "dario@example.com", Comment1, null);

    [Fact]
    public async Task The_watched_set_answers_the_user_the_issues_assigned_to_and_created_by_the_user_and_each_issue_asked_by_uuid_one_linear_lacks_as_not_found()
    {
        var answer = await Asker(LinearQuestion.FeedSet).FeedSetAsync(At(4, 15, 30), [Uuid12, Uuid99], Ct);

        Assert.Null(answer.Failure);
        var set = answer.Value!;
        Assert.Equal(new LinearUser(UserDario, "dario@example.com", "dario"), set.Me);
        Assert.Equal([Row12, Row15], set.Assigned);
        Assert.Equal([Row14], set.Created);
        Assert.Equal([new LinearRowRead(Uuid12, Row12), new LinearRowRead(Uuid99, null)], set.ByUuid);
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    // A list is read to its last page; on the connector route each page is one more run, which asks only
    // the list that has more.
    [Fact]
    public async Task A_list_of_the_watched_set_with_another_page_is_read_to_its_end_each_page_costing_its_own_answer()
    {
        var answer = await Asker(LinearQuestion.FeedSetTwoPages).FeedSetAsync(null, [], Ct);

        Assert.Null(answer.Failure);
        Assert.Equal([Row12, Row15], answer.Value!.Assigned);
        Assert.Equal([Row14], answer.Value.Created);
        Assert.Empty(answer.Value.ByUuid);
        Assert.Equal(2 * CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task The_comments_of_each_issue_asked_are_answered_oldest_first_with_their_author_reply_and_quoted_passage_and_the_issues_asked_by_uuid()
    {
        var answer = await Asker(LinearQuestion.Comments).CommentsAsync([Uuid12, Uuid14], [Uuid14], Ct);

        Assert.Null(answer.Failure);
        var threads = answer.Value!;
        Assert.Equal([Uuid12, Uuid14], threads.Comments.Select(c => c.Uuid));
        Assert.Equal([Question, Inline, Reply], threads.Comments[0].Comments);
        Assert.Empty(threads.Comments[1].Comments);
        Assert.Equal([new LinearRowRead(Uuid14, Row14)], threads.Issues);
        Assert.Equal(CallsPerAnswer, answer.Calls.Count);
    }

    [Fact]
    public async Task Comments_with_another_page_are_read_to_their_end_each_page_costing_its_own_answer()
    {
        var answer = await Asker(LinearQuestion.CommentsTwoPages).CommentsAsync([Uuid12], [], Ct);

        Assert.Null(answer.Failure);
        Assert.Equal([Question, Inline, Reply], Assert.Single(answer.Value!.Comments).Comments);
        Assert.Empty(answer.Value.Issues);
        Assert.Equal(2 * CallsPerAnswer, answer.Calls.Count);
    }

    // An issue deleted between the set's question and the comments' question has no comments to read; on both routes that
    // is an empty list, not a failure of every moved issue. The next set read finds the issue gone.
    [Fact]
    public async Task The_comments_of_an_issue_deleted_since_the_set_was_read_are_none_and_fail_nothing()
    {
        var answer = await Asker(LinearQuestion.CommentsOfAnIssueGone).CommentsAsync([Uuid12], [], Ct);

        Assert.Null(answer.Failure);
        var thread = Assert.Single(answer.Value!.Comments);
        Assert.Equal(Uuid12, thread.Uuid);
        Assert.Empty(thread.Comments);
        Assert.Empty(answer.Value.Issues);
    }

    [Fact]
    public async Task Without_its_means_the_feed_s_questions_answer_not_available_and_ask_linear_nothing()
    {
        var asker = AskerWithoutItsMeans();

        SourceFailure?[] failures =
        [
            (await asker.FeedSetAsync(null, [Uuid12], Ct)).Failure,
            (await asker.CommentsAsync([Uuid12], [Uuid12], Ct)).Failure,
        ];

        Assert.All(failures, f => Assert.Equal(SourceFailureKind.NotAvailable, f?.Kind));
        Assert.All(failures, f => Assert.Contains("Linear", f!.Detail, StringComparison.Ordinal));
        AssertNothingAskedOfLinear();
    }

    protected static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);
}

/// <summary>The question a contract case asks, which picks the fixtures of each route.</summary>
public enum LinearQuestion
{
    Teams,
    Issue,
    IssueNotFound,
    States,
    Watched,
    FeedSet,
    FeedSetTwoPages,
    Comments,
    CommentsTwoPages,
    CommentsOfAnIssueGone,
}
