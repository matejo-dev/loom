using System.Text;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.Linear;
using Loom.Testing;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The connector route of the Linear tracker on recorded <c>stream-json</c>
/// outputs, through the real runner over a fake process: the contract both routes answer, then what only this route does. The
/// streams are written by hand in the shapes of the connector's answers (<c>list_teams</c>, <c>list_issue_statuses</c>,
/// <c>get_issue</c> with <c>fields</c>), every id, key, name, title and address invented; the state history's shape
/// (<c>stateHistory</c>, entries with a <c>state</c> of <c>id</c>, <c>name</c> and <c>type</c>, then <c>startedAt</c> and <c>endedAt</c>) and the words of
/// an issue not found are assumed. One run per question, through the read-only
/// connector the Microsoft 365 and Fireflies reads share, the three read tools alone allowed; the watched issues are one run
/// with one <c>get_issue</c> call per issue. Every run's calls are checked by code. No call reaches Claude Code.
/// </summary>
public sealed class LinearConnectorTests : LinearAskerContract, IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string ListTeams = "mcp__claude_ai_Linear__list_teams";
    private const string ListStates = "mcp__claude_ai_Linear__list_issue_statuses";
    private const string GetIssue = "mcp__claude_ai_Linear__get_issue";
    private const string GetUser = "mcp__claude_ai_Linear__get_user";
    private const string ListIssues = "mcp__claude_ai_Linear__list_issues";
    private const string ListComments = "mcp__claude_ai_Linear__list_comments";

    private readonly TempFolder _folder = new();
    private FakeCliProcess? _withoutTheConnector;

    public void Dispose() => _folder.Dispose();

    protected override int CallsPerAnswer => 1;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Linear", "Fixtures", name), Encoding.UTF8);

    private LinearConnector Connector(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new LinearConnectorOptions(Model, _folder.Path));

    private static FakeCliProcess Printing(params string[] streams) =>
        FakeCliProcess.Printing([Fixture("linear-probe.jsonl"), .. streams.Select(Fixture)]);

    protected override ILinearAsker Asker(LinearQuestion question) => Connector(Printing(Streams(question)));

    // The streams a question's runs print after the probe: one per run.
    private static string[] Streams(LinearQuestion question) => question switch
    {
        LinearQuestion.Teams => ["linear-teams.jsonl"],
        LinearQuestion.Issue => ["linear-issue.jsonl"],
        LinearQuestion.IssueNotFound => ["linear-issue-not-found.jsonl"],
        LinearQuestion.States => ["linear-states.jsonl"],
        LinearQuestion.FeedSet => ["linear-feed-set.jsonl"],
        LinearQuestion.FeedSetTwoPages => ["linear-feed-set-page-1.jsonl", "linear-feed-set-page-2.jsonl"],
        LinearQuestion.Comments => ["linear-feed-comments.jsonl"],
        LinearQuestion.CommentsTwoPages => ["linear-feed-comments-page-1.jsonl", "linear-feed-comments-page-2.jsonl"],
        LinearQuestion.CommentsOfAnIssueGone => ["linear-feed-comments-issue-gone.jsonl"],
        _ => ["linear-watched.jsonl"],
    };

    protected override ILinearAsker AskerWithoutItsMeans()
    {
        _withoutTheConnector = FakeCliProcess.Printing(Fixture("linear-probe-no-connector.jsonl"));
        return Connector(_withoutTheConnector);
    }

    // Each question probes, and the probe stops at the init event, before the model's first turn: no read was ever run.
    protected override void AssertNothingAskedOfLinear() =>
        Assert.All(_withoutTheConnector!.Invocations, i => Assert.DoesNotContain("--allowedTools", i.Arguments));

    [Fact]
    public async Task Questions_probe_once_then_run_with_the_three_read_tools_alone_and_every_other_server_and_tool_denied()
    {
        var process = Printing("linear-teams.jsonl", "linear-issue.jsonl", "linear-states.jsonl", "linear-watched.jsonl");
        var connector = Connector(process);

        await connector.TeamsAsync(Ct);
        await connector.IssueAsync("ABC-12", Ct);
        await connector.StatesAsync(TeamAbc, Ct);
        await connector.IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Equal(5, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[0].Arguments);
        foreach (var call in process.Invocations)
        {
            Assert.Equal(["-p", "--output-format", "stream-json", "--verbose"], call.Arguments.Take(4));
            AssertFlag(call, "--model", Model);
            AssertFlag(call, "--tools", "");
            AssertFlag(call, "--setting-sources", "");
            AssertFlag(call, "--permission-mode", "dontAsk");
            Assert.Contains("--no-session-persistence", call.Arguments);
            Assert.Contains("ANTHROPIC_*", call.RemovedVariables);
            Assert.Contains("CLAUDE*", call.RemovedVariables);
            Assert.Contains("MCP_CONNECTION_NONBLOCKING", call.RemovedVariables);
        }

        // Every other server as a whole, then every other tool by name: the connector's other reads and its write tools, and
        // the other servers' tools.
        foreach (var read in process.Invocations.Skip(1))
        {
            AssertFlag(read, "--allowedTools", $"{ListTeams},{ListStates},{GetIssue}");
            AssertFlag(
                read,
                "--disallowedTools",
                "mcp__claude_ai_Example_Notes,mcp__claude_ai_Example_Wiki,"
                + "mcp__claude_ai_Linear__list_issues,mcp__claude_ai_Linear__list_comments,mcp__claude_ai_Linear__save_issue,"
                + "mcp__claude_ai_Linear__save_comment,mcp__claude_ai_Linear__get_user,mcp__claude_ai_Example_Notes__search");
        }
    }

    // Every argument is loom's. The issue's fields are asked by name, so that its description
    // and comments never enter the model's context; the history only for a watched issue.
    [Fact]
    public async Task Each_question_names_its_tool_and_exactly_loom_s_arguments()
    {
        var process = Printing("linear-teams.jsonl", "linear-issue.jsonl", "linear-states.jsonl", "linear-watched.jsonl");
        var connector = Connector(process);

        await connector.TeamsAsync(Ct);
        await connector.IssueAsync("ABC-12", Ct);
        await connector.StatesAsync(TeamAbc, Ct);
        await connector.IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        var (teams, issue, states, watched) = (process.Invocations[1].StandardInput!, process.Invocations[2].StandardInput!, process.Invocations[3].StandardInput!, process.Invocations[4].StandardInput!);
        Assert.Contains("list_teams", teams, StringComparison.Ordinal);
        Assert.Contains("get_issue", issue, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"ABC-12\"", issue, StringComparison.Ordinal);
        Assert.Contains("\"fields\"", issue, StringComparison.Ordinal);
        Assert.All(LinearConnector.IssueFields, field => Assert.Contains($"\"{field}\"", issue, StringComparison.Ordinal));
        Assert.DoesNotContain("stateHistory", issue, StringComparison.Ordinal);
        Assert.Contains("list_issue_statuses", states, StringComparison.Ordinal);
        Assert.Contains($"\"team\":\"{TeamAbc}\"", states, StringComparison.Ordinal);
        Assert.All([Uuid12, Uuid99, Uuid14], uuid => Assert.Contains(uuid, watched, StringComparison.Ordinal));
        Assert.Contains("stateHistory", watched, StringComparison.Ordinal);
    }

    // One run per poll for the watched issues, not
    // one run per issue.
    [Fact]
    public async Task The_watched_issues_are_one_run_with_one_get_issue_call_per_issue_costing_one_call()
    {
        var process = Printing("linear-watched.jsonl");

        var answer = await Connector(process).IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Null(answer.Failure);
        Assert.Equal(2, process.Invocations.Count);
        var call = Assert.Single(answer.Calls);
        Assert.Equal(("ClaudeSubscription", ProviderBilling.Plan, Model, 0.011), (call.Provider, call.Billing, call.Model, call.CostUsd));
    }

    // The set of calls is checked by code, each id once and nothing else.
    [Theory]
    [InlineData("linear-watched-twice.jsonl")]
    [InlineData("linear-watched-one-missing.jsonl")]
    [InlineData("linear-watched-another-id.jsonl")]
    public async Task A_watched_run_that_reads_an_issue_twice_leaves_one_out_or_reads_another_fails_as_format_not_understood_with_its_cost(string stream)
    {
        var answer = await Connector(Printing(stream)).IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
        Assert.Null(answer.Value);
        Assert.Single(answer.Calls);
    }

    [Theory]
    [InlineData("linear-issue-other-arguments.jsonl")]
    [InlineData("linear-issue-other-tool.jsonl")]
    public async Task A_run_that_asks_with_other_arguments_or_another_tool_fails_as_format_not_understood(string stream)
    {
        var answer = await Connector(Printing(stream)).IssueAsync("ABC-12", Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
        Assert.Null(answer.Value);
    }

    // Fail-closed on an init that offers a tool outside the three reads, with the
    // kind; the next question probes again.
    [Fact]
    public async Task A_run_whose_init_offers_a_write_tool_is_stopped_there_as_not_read_only_and_the_next_question_probes_again()
    {
        var process = Printing("linear-issue-write-tool-offered.jsonl", "linear-probe.jsonl", "linear-issue.jsonl");
        var connector = Connector(process);

        var refused = await connector.IssueAsync("ABC-12", Ct);
        var again = await connector.IssueAsync("ABC-12", Ct);

        Assert.Equal(SourceFailureKind.NotReadOnly, refused.Failure?.Kind);
        Assert.Contains("save_issue", refused.Failure!.Detail, StringComparison.Ordinal);
        Assert.Equal("ABC-12", again.Value?.Identifier);
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
    }

    // The connector missing names what to do.
    [Fact]
    public async Task Without_the_linear_connector_the_question_says_to_connect_linear()
    {
        var answer = await Connector(FakeCliProcess.Printing(Fixture("linear-probe-no-connector.jsonl"))).TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, answer.Failure?.Kind);
        Assert.Contains("connect Linear", answer.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(answer.Calls);
    }

    // A tool error other than "not found" is a question that could not be reached, its run's cost counted.
    [Fact]
    public async Task A_tool_error_other_than_not_found_is_unreachable_with_its_cost_counted()
    {
        var answer = await Connector(Printing("linear-issue-tool-error.jsonl")).IssueAsync("ABC-12", Ct);

        Assert.Equal(SourceFailureKind.Unreachable, answer.Failure?.Kind);
        Assert.Contains("429", answer.Failure!.Detail, StringComparison.Ordinal);
        Assert.Single(answer.Calls);
    }

    // One page of teams is read; a workspace whose teams do not fit in it fails the read, which keeps
    // the last keys, rather than claiming for some teams only.
    [Fact]
    public async Task Teams_answered_with_another_page_after_this_one_fail_as_format_not_understood()
    {
        var answer = await Connector(Printing("linear-teams-next-page.jsonl")).TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
        Assert.Single(answer.Calls);
    }

    // The feed's runs go through a read-only connector of their own, so that its
    // four reads (the user, the issue lists, an issue with its description, the comments) are never offered to the tracker's
    // runs, whose descriptions and comments stay out of the model's context, and the tracker's reads are
    // never offered to the feed's. Each guard probes once.
    // Claude Code printed its init while the Linear connector was still connecting, listed as
    // "pending" with none of its tools; the next run offered them. A try that failed, noticed after several in a row,
    // not the connector gone, noticed at once.
    [Fact]
    public async Task A_probe_that_finds_the_connector_still_connecting_is_a_try_that_failed_not_the_connector_gone()
    {
        var connector = Connector(FakeCliProcess.Printing([Fixture("linear-probe-pending.jsonl")]));

        var answer = await connector.TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.Unreachable, answer.Failure?.Kind);
        Assert.Contains("still connecting", answer.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_whose_init_finds_the_connector_still_connecting_is_a_try_that_failed_and_the_next_read_probes_again()
    {
        var process = Printing("linear-probe-pending.jsonl", "linear-probe.jsonl", "linear-teams.jsonl");
        var connector = Connector(process);

        var pending = await connector.TeamsAsync(Ct);
        var next = await connector.TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.Unreachable, pending.Failure?.Kind);
        Assert.Null(next.Failure);
        Assert.Equal(4, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
    }

    [Fact]
    public async Task The_feed_s_questions_run_on_a_guard_of_their_own_with_its_four_reads_alone_while_the_tracker_keeps_its_three()
    {
        var process = Printing("linear-teams.jsonl", "linear-probe.jsonl", "linear-feed-set.jsonl", "linear-feed-comments.jsonl");
        var connector = Connector(process);

        await connector.TeamsAsync(Ct);
        await connector.FeedSetAsync(At(4, 15, 30), [Uuid12, Uuid99], Ct);
        await connector.CommentsAsync([Uuid12, Uuid14], [Uuid14], Ct);

        Assert.Equal(5, process.Invocations.Count);
        AssertFlag(process.Invocations[1], "--allowedTools", $"{ListTeams},{ListStates},{GetIssue}");
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
        foreach (var read in process.Invocations.Skip(3))
        {
            AssertFlag(read, "--allowedTools", $"{GetUser},{ListIssues},{GetIssue},{ListComments}");
            AssertFlag(
                read,
                "--disallowedTools",
                "mcp__claude_ai_Example_Notes,mcp__claude_ai_Example_Wiki,"
                + "mcp__claude_ai_Linear__list_teams,mcp__claude_ai_Linear__list_issue_statuses,mcp__claude_ai_Linear__save_issue,"
                + "mcp__claude_ai_Linear__save_comment,mcp__claude_ai_Example_Notes__search");
        }
    }

    // The model fills in a tool's defaults, so loom writes them all out, and a call whose
    // arguments are not exactly loom's is refused.
    [Fact]
    public async Task A_feed_run_whose_list_call_adds_an_argument_loom_did_not_ask_fails_as_format_not_understood_with_its_cost()
    {
        var answer = await Connector(Printing("linear-feed-set-other-arguments.jsonl")).FeedSetAsync(At(4, 15, 30), [Uuid12, Uuid99], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
        Assert.Null(answer.Value);
        Assert.Single(answer.Calls);
    }

    private static void AssertFlag(CliInvocation invocation, string flag, string value)
    {
        var at = invocation.Arguments.ToList().IndexOf(flag);
        Assert.True(at >= 0, $"{flag} is missing");
        Assert.Equal(value, invocation.Arguments[at + 1]);
    }
}
