using Loom.Core.Intake;
using Loom.Sources.ClaudeCode;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// The origin the session feed reports with each excerpt: the <c>origin</c> remote and the
/// branch of the excerpt's human turns, read from repositories laid out on disk by hand, as git lays them out. The feed
/// makes no network call and does not read the URL as an Azure DevOps repository; it reports only what is certain.
/// </summary>
public sealed class ClaudeCodeSessionOriginTests : IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string Branch = "feature/migrate-ledger";
    private const string OrdersRemote = "https://dexter@dev.azure.com/example/Platform/_git/orders";

    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();
    private readonly FakeTimeProvider _time = new(Now);

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Projects => Path.Combine(_root.Path, "claude", "projects");

    /// <summary>A repository folder under the test's root, with <paramref name="originUrl"/> as its origin.</summary>
    private string Repo(string name, string? originUrl = OrdersRemote) =>
        GitFolder.Repository(Path.Combine(_root.Path, "repos", name), originUrl);

    private static DateTimeOffset At(int minute) => new(2026, 11, 4, 8, minute, 0, TimeSpan.Zero);

    /// <summary>The origin of the one excerpt a new session yields, written by <paramref name="write"/>.</summary>
    private async Task<GitOrigin?> OriginAsync(string cwd, Action<ClaudeSessionFile> write)
    {
        var session = new ClaudeSessionFile(Projects, SessionId, cwd, Branch);
        write(session);
        session.Write(Now.AddMinutes(-10));

        var poll = await new ClaudeCodeSessionFeed(new ClaudeCodeSessionOptions(Projects, [], Zone), _time)
            .PollAsync(new Dictionary<Loom.Core.SourceKey, Watermark>(), [], Ct);

        return Assert.Single(Assert.Single(poll.Sources).Excerpts).Origin;
    }

    [Fact]
    public async Task Turns_in_a_subfolder_of_a_repository_report_its_origin_remote_and_their_branch()
    {
        var cwd = Path.Combine(Repo("orders"), "src", "Ledger");
        Directory.CreateDirectory(cwd);

        var origin = await OriginAsync(cwd, s => s
            .User(At(1), "After the migration PR is merged I open the cleanup item.")
            .Claude(At(2), "Noted."));

        Assert.Equal(new GitOrigin(OrdersRemote, Branch), origin);
    }

    [Fact]
    public async Task A_worktree_reports_the_origin_of_the_repository_it_belongs_to()
    {
        var main = Repo("orders");
        var worktree = GitFolder.Worktree(main, Path.Combine(_root.Path, "repos", "orders.worktrees", "migrate-ledger"), "migrate-ledger");

        var origin = await OriginAsync(worktree, s => s.User(At(1), "After the PR is merged I open the cleanup item."));

        Assert.Equal(new GitOrigin(OrdersRemote, Branch), origin);
    }

    [Fact]
    public async Task Human_turns_on_two_branches_of_one_repository_report_the_remote_without_a_branch()
    {
        var cwd = Repo("orders");

        var origin = await OriginAsync(cwd, s => s
            .User(At(1), "First the ledger.")
            .MovesTo(cwd, "feature/export-split")
            .User(At(3), "Then the export."));

        Assert.Equal(new GitOrigin(OrdersRemote, null), origin);
    }

    [Fact]
    public async Task Human_turns_in_two_repositories_report_no_origin()
    {
        var orders = Repo("orders");
        var billing = Repo("billing", "https://dev.azure.com/example/Platform/_git/billing");

        var origin = await OriginAsync(orders, s => s
            .User(At(1), "First the ledger.")
            .MovesTo(billing, Branch)
            .User(At(3), "Then the invoices."));

        Assert.Null(origin);
    }

    [Fact]
    public async Task Only_the_human_turns_decide_the_origin()
    {
        var orders = Repo("orders");
        var billing = Repo("billing", "https://dev.azure.com/example/Platform/_git/billing");

        var origin = await OriginAsync(orders, s => s
            .User(At(1), "After the PR is merged I open the cleanup item.")
            .MovesTo(billing, "main")
            .Claude(At(2), "I looked at billing as well."));

        Assert.Equal(new GitOrigin(OrdersRemote, Branch), origin);
    }

    public static TheoryData<string> NoOrigin => ["no repository", "no origin remote", "folder deleted"];

    [Theory]
    [MemberData(nameof(NoOrigin))]
    public async Task A_folder_outside_any_repository_one_without_an_origin_or_one_that_no_longer_exists_reports_no_origin(string what)
    {
        var cwd = what switch
        {
            "no repository" => Directory.CreateDirectory(Path.Combine(_root.Path, "notes")).FullName,
            "no origin remote" => GitFolder.Repository(Path.Combine(_root.Path, "repos", "local"), originUrl: null),
            _ => Path.Combine(_root.Path, "repos", "gone"),
        };

        var origin = await OriginAsync(cwd, s => s.User(At(1), "After the PR is merged I open the cleanup item."));

        Assert.Null(origin);
    }

    [Fact]
    public async Task A_remote_outside_azure_devops_is_reported_as_it_is()
    {
        var cwd = Repo("tools", "git@github.com:example/tools.git");

        var origin = await OriginAsync(cwd, s => s.User(At(1), "Fix #12 tomorrow."));

        Assert.Equal(new GitOrigin("git@github.com:example/tools.git", Branch), origin);
    }

    [Fact]
    public async Task The_origin_does_not_change_the_context_or_the_text_sent_to_the_extraction()
    {
        var cwd = Repo("orders");
        var session = new ClaudeSessionFile(Projects, SessionId, cwd, Branch).User(At(1), "I open the cleanup item.");
        session.Write(Now.AddMinutes(-10));

        var excerpt = Assert.Single(Assert.Single((await new ClaudeCodeSessionFeed(
            new ClaudeCodeSessionOptions(Projects, [], Zone), _time).PollAsync(new Dictionary<Loom.Core.SourceKey, Watermark>(), [], Ct)).Sources).Excerpts);

        Assert.Equal($"Claude Code session {SessionId}, project folder {cwd}, branch {Branch}", excerpt.Context);
        Assert.DoesNotContain("dev.azure.com", excerpt.Text, StringComparison.Ordinal);
    }
}
