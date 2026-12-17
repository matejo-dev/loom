using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Loom.Core.Intake;
using Loom.Sources.Linear;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The key route of the Linear tracker over a fake GraphQL endpoint: the
/// contract both routes answer, then what only this route does. The bodies are written from Linear's documentation as general
/// knowledge (the endpoint, the key in the <c>Authorization</c> header with no <c>Bearer</c>, <c>issue(id:)</c> taking the
/// identifier, <c>issues(filter: { id: { in: … } })</c>, <c>stateHistory</c>, errors under <c>errors[].extensions.code</c>),
/// every id, key, name, title and address invented. The fake answers each request by the operation its query document
/// declares: <c>Teams</c>, <c>Issue</c>, <c>States</c>, <c>Watched</c>. No case calls Linear.
/// </summary>
public sealed class LinearGraphQlTests : LinearAskerContract, IDisposable
{
    private const string Key = "lin_api_fake00000000000000000000000000000000";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeLinearApi _api = new();

    public LinearGraphQlTests()
    {
        _api.Answers("Teams", Fixture("graphql-teams.json"))
            .Answers("Issue", Fixture("graphql-issue.json"))
            .Answers("States", Fixture("graphql-states.json"))
            .Answers("Watched", Fixture("graphql-watched.json"))
            .Answers("FeedSet", Fixture("graphql-feed-set.json"))
            .Answers("Comments", Fixture("graphql-comments.json"));
    }

    public void Dispose() => _api.Dispose();

    protected override int CallsPerAnswer => 0;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Linear", "Fixtures", name), Encoding.UTF8);

    private LinearGraphQl GraphQl(string? key = Key) =>
        new(new LinearKeyOptions(key), () => new HttpClient(_api, disposeHandler: false), _time);

    protected override ILinearAsker Asker(LinearQuestion question)
    {
        switch (question)
        {
            case LinearQuestion.IssueNotFound:
                _api.Answers("Issue", Fixture("graphql-issue-not-found.json"));
                break;
            case LinearQuestion.FeedSetTwoPages:
                _api.Answers("FeedSet", Page("graphql-feed-set-page-1.json"), Page("graphql-feed-set-page-2.json"));
                break;
            case LinearQuestion.CommentsTwoPages:
                _api.Answers("Comments", Page("graphql-comments-page-1.json"), Page("graphql-comments-page-2.json"));
                break;
            case LinearQuestion.CommentsOfAnIssueGone:
                _api.Answers("Comments", Fixture("graphql-comments-none.json"));
                break;
            default:
                break;
        }

        return GraphQl();
    }

    private static FakeLinearAnswer Page(string fixture) => new(HttpStatusCode.OK, Fixture(fixture));

    // A request body with its spaces, line breaks and quotes taken out, so that a filter reads the same whether it is written in
    // the query document or passed as a variable.
    private static string Flat(string body) =>
        Regex.Replace(body.Replace("\\n", "", StringComparison.Ordinal).Replace("\\\"", "", StringComparison.Ordinal), @"[\s""]", "");

    // Written against Linear's published schema: one request
    // per question, named FeedSet and Comments; the user is the viewer; the lists filter on isMe and on updatedAt after the
    // instant given, and ask for 250 rows; the issues asked by uuid include archived ones; the comments are asked by creation,
    // 250 at a time. Never a mutation.
    [Fact]
    public async Task The_feed_s_questions_are_one_request_each_filtering_on_the_user_and_the_instant_with_linear_s_largest_pages()
    {
        var graphQl = GraphQl();

        await graphQl.FeedSetAsync(At(4, 15, 30), [Uuid12, Uuid99], Ct);
        await graphQl.CommentsAsync([Uuid12, Uuid14], [Uuid14], Ct);

        Assert.Equal(["FeedSet", "Comments"], _api.Requests.Select(r => r.Operation));
        var (set, comments) = (Flat(_api.Requests[0].Body), Flat(_api.Requests[1].Body));
        Assert.Contains("viewer{", set, StringComparison.Ordinal);
        Assert.Contains("assignee:{isMe:{eq:true}}", set, StringComparison.Ordinal);
        Assert.Contains("creator:{isMe:{eq:true}}", set, StringComparison.Ordinal);
        Assert.Contains("updatedAt:{gt:2026-12-04T15:30:00.000Z}", set, StringComparison.Ordinal);
        Assert.Contains("first:250", set, StringComparison.Ordinal);
        Assert.Contains("includeArchived:true", set, StringComparison.Ordinal);
        Assert.All([Uuid12, Uuid99], uuid => Assert.Contains(uuid, set, StringComparison.Ordinal));
        Assert.Contains("orderBy:createdAt", comments, StringComparison.Ordinal);
        // Archived comments too, as the issues asked by uuid.
        Assert.Contains("first:250,includeArchived:true,orderBy:createdAt", comments, StringComparison.Ordinal);
        Assert.Contains("first:250", comments, StringComparison.Ordinal);
        Assert.All([Uuid12, Uuid14], uuid => Assert.Contains(uuid, comments, StringComparison.Ordinal));
        Assert.All(_api.Requests, r => Assert.DoesNotContain("mutation", r.Body, StringComparison.OrdinalIgnoreCase));
    }

    protected override ILinearAsker AskerWithoutItsMeans() => GraphQl(key: null);

    protected override void AssertNothingAskedOfLinear() => Assert.Empty(_api.Requests);

    [Fact]
    public async Task Each_question_is_one_post_to_linear_s_graphql_endpoint_with_the_key_as_the_authorization_header_and_no_bearer()
    {
        var graphQl = GraphQl();

        await graphQl.TeamsAsync(Ct);
        await graphQl.IssueAsync("ABC-12", Ct);
        await graphQl.StatesAsync(TeamAbc, Ct);
        await graphQl.IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Equal(["Teams", "Issue", "States", "Watched"], _api.Requests.Select(r => r.Operation));
        Assert.All(_api.Requests, r => Assert.Equal((HttpMethod.Post, new Uri(LinearGraphQl.Endpoint), Key), (r.Method, r.Uri, r.Authorization)));
        Assert.Contains("ABC-12", _api.Requests[1].Body, StringComparison.Ordinal);
        Assert.Contains(TeamAbc, _api.Requests[2].Body, StringComparison.Ordinal);
        Assert.All([Uuid12, Uuid99, Uuid14], uuid => Assert.Contains(uuid, _api.Requests[3].Body, StringComparison.Ordinal));
    }

    // Checked against Linear's published schema: a connection answers 50 rows unless asked for more and leaves archived issues out unless asked, so
    // the teams, the states and the watched issues ask for 250, the watched issues include archived ones (an archived issue
    // is "was archived", as on the connector route, not "not found"), and the state history is read from its newest end.
    [Fact]
    public async Task Every_list_asks_for_linear_s_largest_page_and_the_watched_read_includes_archived_issues_and_the_newest_history()
    {
        var graphQl = GraphQl();

        await graphQl.TeamsAsync(Ct);
        await graphQl.StatesAsync(TeamAbc, Ct);
        await graphQl.IssuesAsync([Uuid12], Ct);

        var (teams, states, watched) = (_api.Requests[0].Body, _api.Requests[1].Body, _api.Requests[2].Body);
        Assert.Contains("teams(first: 250)", teams, StringComparison.Ordinal);
        Assert.Contains("states(first: 250)", states, StringComparison.Ordinal);
        Assert.Contains("first: 250, includeArchived: true", watched, StringComparison.Ordinal);
        Assert.Contains("stateHistory(last: 250)", watched, StringComparison.Ordinal);
    }

    // A query Linear refuses as written (HTTP 400 with no code loom knows) is a shape loom does not match, noticed
    // as a format failure and not retried, rather than a network failure.
    [Fact]
    public async Task A_query_refused_as_written_is_format_not_understood_and_not_retried()
    {
        _api.Answers("Teams", new FakeLinearAnswer(HttpStatusCode.BadRequest,
            """{"errors":[{"message":"Cannot query field \"teams\".","extensions":{"code":"GRAPHQL_VALIDATION_FAILED"}}]}"""));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
        Assert.Single(_api.Requests);
    }

    // Only the four query documents the adapter holds, whatever the key allows.
    [Fact]
    public async Task No_request_body_ever_holds_a_mutation()
    {
        var graphQl = GraphQl();
        _api.Answers("Issue", new FakeLinearAnswer(HttpStatusCode.OK, Fixture("graphql-issue.json")), new FakeLinearAnswer(HttpStatusCode.OK, Fixture("graphql-issue-not-found.json")));

        await graphQl.TeamsAsync(Ct);
        await graphQl.IssueAsync("ABC-12", Ct);
        await graphQl.IssueAsync("ABC-99", Ct);
        await graphQl.StatesAsync(TeamAbc, Ct);
        await graphQl.IssuesAsync([Uuid12, Uuid99, Uuid14], Ct);

        Assert.Equal(5, _api.Requests.Count);
        Assert.All(_api.Requests, r => Assert.DoesNotContain("mutation", r.Body, StringComparison.OrdinalIgnoreCase));
    }

    // A refused key is "credentials", its detail naming the setting and never the key.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK)]
    public async Task A_refused_key_is_credentials_naming_linear_api_key_and_never_the_key(HttpStatusCode status)
    {
        _api.Answers("Teams", new FakeLinearAnswer(status, Fixture("graphql-unauthenticated.json")));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.Credentials, answer.Failure?.Kind);
        Assert.Contains("LinearApiKey", answer.Failure!.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, answer.Failure.Detail, StringComparison.Ordinal);
        Assert.Single(_api.Requests);
    }

    // Rate limits (429, or Linear's RATELIMITED) and 5xx are retried as GitHub's are, once,
    // then "unreachable".
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "graphql-ratelimited.json")]
    [InlineData(HttpStatusCode.BadRequest, "graphql-ratelimited.json")]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)]
    public async Task A_rate_limit_or_a_server_error_twice_is_retried_once_then_unreachable(HttpStatusCode status, string? body)
    {
        _api.Answers("Teams", new FakeLinearAnswer(status, body is null ? "{}" : Fixture(body)));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.Unreachable, answer.Failure?.Kind);
        Assert.Equal(2, _api.Requests.Count);
    }

    [Fact]
    public async Task A_rate_limit_once_then_an_answer_is_answered()
    {
        _api.Answers(
            "Teams",
            new FakeLinearAnswer(HttpStatusCode.TooManyRequests, Fixture("graphql-ratelimited.json"), TimeSpan.Zero),
            new FakeLinearAnswer(HttpStatusCode.OK, Fixture("graphql-teams.json")));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Null(answer.Failure);
        Assert.Equal(["ABC", "OPS"], answer.Value!.Select(t => t.Key));
        Assert.Equal(2, _api.Requests.Count);
    }

    // As GitHub's retries: a wait over a minute is not waited for; the next poll is the retry.
    [Fact]
    public async Task A_rate_limit_asking_to_wait_over_a_minute_is_not_waited_for_and_is_unreachable()
    {
        _api.Answers("Teams", new FakeLinearAnswer(HttpStatusCode.TooManyRequests, Fixture("graphql-ratelimited.json"), TimeSpan.FromMinutes(2)));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.Unreachable, answer.Failure?.Kind);
        Assert.Single(_api.Requests);
    }

    // The key is never shown.
    [Fact]
    public void The_key_route_s_options_never_print_the_key()
    {
        Assert.DoesNotContain(Key, new LinearKeyOptions(Key).ToString(), StringComparison.Ordinal);
    }

    // No key names the key to create, with the Read permission alone.
    [Fact]
    public async Task Without_a_key_the_question_names_linear_api_key_and_the_read_permission()
    {
        var answer = await GraphQl(key: null).TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, answer.Failure?.Kind);
        Assert.Contains("LinearApiKey", answer.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("Read", answer.Failure.Detail, StringComparison.Ordinal);
    }

    // As on the connector route.
    [Fact]
    public async Task Teams_answered_with_another_page_after_this_one_fail_as_format_not_understood()
    {
        _api.Answers("Teams", Fixture("graphql-teams-next-page.json"));

        var answer = await GraphQl().TeamsAsync(Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
    }
}
