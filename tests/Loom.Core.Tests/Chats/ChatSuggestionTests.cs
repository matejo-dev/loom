using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Suggesting;
using Loom.Testing;
using static Loom.Core.Tests.Chats.ChatWorld;

namespace Loom.Core.Tests.Chats;

/// <summary>
/// What an analysed chat makes, through the application.
/// Every step becomes an open suggestion typed <c>chat:&lt;kind of work&gt;</c>, every suggestion <c>chat:note</c>, an owner not
/// stated included; no candidate, no flyout, no digest. A step's date is written into the suggestion's text so that the
/// capture box reads it back; a condition is not carried. A step that changes a step of a confirmed plan proposes "change
/// this step?" as every source does. The type's words read "Teams chat".
/// </summary>
public sealed class ChatSuggestionTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateOnly Tuesday = new(2026, 11, 10);
    private static readonly DateOnly NextThursday = new(2026, 11, 12);
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;

    private readonly FakeChats _chats = new();
    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public ChatSuggestionTests()
    {
        _h = new CoreHarness(workTracker: _tracker, chats: _chats);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // The first read at 09:30 UTC; then Elena asks, the user answers at 10:05, and the chats are read at 10:30 with the
    // extraction answering <paramref name="answer"/>.
    private async Task<IReadOnlyList<SuggestionView>> ChatAsync(ExtractionResult answer)
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Says(Elena, "Elena Rossi", At(10, 0), "Can you send me the capacity numbers?");
        _chats.Writes(Elena, At(10, 5), "Sure, I'll send them");
        _h.Extraction.Yields(answer);
        await ReadAtAsync(_h, At(10, 30));
        return (await _h.App.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions;
    }

    [Fact]
    public async Task Every_step_and_every_suggestion_of_a_chat_become_open_suggestions_typed_and_worded_as_a_teams_chats_and_no_candidate()
    {
        var shown = await ChatAsync(Extracted.With(
            steps: [Extracted.Manual("Send Elena the capacity numbers", ExtractedAction.SendMessage)],
            suggestions: ["A dashboard for the nightly export"]));

        Assert.Equal(
            [
                ("chat:note", "Teams chat · note", "A dashboard for the nightly export"),
                ("chat:send_message", "Teams chat · message", "Send Elena the capacity numbers"),
            ],
            shown.Select(s => (s.Type, s.Label, s.Text)).Order());
        Assert.All(shown, s => Assert.Equal("Teams chat with Elena Rossi, Wed 4 Nov, 11:05", s.SourceLine));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(SourceKind.Chat, Assert.Single(ChatRequests(_h)).SourceKind);
    }

    [Fact]
    public async Task A_step_whose_owner_is_not_stated_becomes_a_suggestion_too()
    {
        var shown = await ChatAsync(Extracted.Plan(
            new ExtractedStep(ExtractedAction.Investigate, ExtractedTrigger.Manual, [], [], null, "Find out why the export failed", OwnerStated: false)));

        var one = Assert.Single(shown);
        Assert.Equal(("chat:investigate", "Find out why the export failed"), (one.Type, one.Text));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task A_chat_raises_no_flyout_and_no_digest()
    {
        await ChatAsync(Extracted.With(
            steps: [Extracted.OnDate("Send Elena the capacity numbers", Thursday, ExtractedAction.SendMessage)],
            suggestions: ["A dashboard for the nightly export"]));

        Assert.Null(await _h.FlyoutAsync());
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    // "Remind me" saves what the user saw, so the capture box reads the step's date back from the text.
    [Fact]
    public async Task A_steps_date_is_written_into_the_suggestion_so_that_the_capture_box_reads_it_back_and_a_condition_is_not_carried()
    {
        var shown = await ChatAsync(Extracted.Plan(
            Extracted.OnDate("Send Elena the capacity numbers", Thursday, ExtractedAction.SendMessage),
            Extracted.OnConditions("Check the export again", "Luca pushes the fix")));

        var dated = shown.Single(s => s.Type == "chat:send_message");
        Assert.StartsWith("Send Elena the capacity numbers", dated.Text, StringComparison.Ordinal);
        Assert.Equal(CoreHarness.StartOfDay(Thursday), Capture.Read(dated.Text, _h.Time.GetUtcNow(), CoreHarness.Settings).At);
        Assert.Equal("Check the export again", shown.Single(s => s.Type == "chat:remind").Text);
    }

    // A chat step that changes a step of a confirmed plan proposes "change this
    // step?" as every source does, and becomes no suggestion.
    [Fact]
    public async Task A_chat_step_giving_a_confirmed_step_another_date_raises_change_this_step_and_no_suggestion()
    {
        var plan = await _h.ConfirmedAsync(
            new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Time, [], ["PR 1301"], Tuesday, "Review the ledger migration"));

        var shown = await ChatAsync(Extracted.Plan(
            new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Time, [], ["PR 1301"], NextThursday, "Review the ledger migration")));

        var change = Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.ChangeStep);
        Assert.Equal((plan.Id, plan.Steps.Single().Id), (change.Plan, change.Steps.Single()));
        Assert.Equal(new NewValue(DueAt: CoreHarness.StartOfDay(NextThursday)), change.NewValue);
        Assert.Empty(shown);
    }

    // The source kind chat reads "Teams chat"; a kind loom has no words for shows the type as it is.
    [Theory]
    [InlineData("chat:send_message", "Teams chat · message")]
    [InlineData("chat:note", "Teams chat · note")]
    [InlineData("chat:review_pull_request", "Teams chat · PR review")]
    public void A_chat_type_in_words_reads_teams_chat(string type, string label)
    {
        Assert.Equal(label, SuggestionTypes.Label(type));
    }

    [Theory]
    [InlineData("work_item:note", "Work item · note")]
    [InlineData("fax:note", "fax:note")]
    public void A_work_items_type_still_reads_work_item_and_a_kind_loom_has_no_words_for_is_shown_as_it_is(string type, string label)
    {
        Assert.Equal(label, SuggestionTypes.Label(type));
    }

    [Fact]
    public void A_chats_suggestion_is_typed_chat_note()
    {
        Assert.Equal("chat:note", SuggestionTypes.Note(SourceKind.Chat));
    }
}
