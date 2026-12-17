using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The folder of each card in the panel's folder view: the project or repository of its source, as
/// the feed that reports it names it, on the candidate's card, on its decisions, on its steps in *Your list* and on its
/// answer; "Other" for what no feed places.
/// </summary>
public sealed class CardFoldersTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly SourceKey PrThread = new("ado-pr:example/Platform/orders/1301");
    private static readonly SourceKey Unplaced = new("ado-pr:example/Platform/orders/1302");

    private readonly ScriptedFeed _feed = new("ado-prs")
    {
        Folders = source => source == PrThread ? "orders" : null,
    };

    private readonly CoreHarness _h;

    public CardFoldersTests() => _h = new CoreHarness(feed: _feed);

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_card_from_a_source_its_feed_places_carries_that_folder_while_waiting_on_your_list_due_and_answered()
    {
        await ReadAsync(PrThread, "Dario: I will drop LEDGER_OLD on Thursday.", Extracted.OnDate("Drop LEDGER_OLD", Thursday));

        var candidate = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal("orders", candidate.Folder);

        await _h.App.AnswerCandidateAsync(candidate.Id, CandidateOptionKind.Confirm, Ct);
        var panel = await _h.App.GetPanelAsync(Ct);
        Assert.Equal("orders", Assert.Single(panel.List).Folder);
        Assert.Equal("orders", Assert.Single(panel.Answered).Folder);

        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddMinutes(1));
        Assert.Equal("orders", Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions).Folder);
    }

    [Fact]
    public async Task A_card_from_a_source_no_feed_places_and_one_from_pasted_text_are_in_other()
    {
        await ReadAsync(Unplaced, "Dario: I will drop LEDGER_OLD on Thursday.", Extracted.OnDate("Drop LEDGER_OLD", Thursday));
        _h.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", Thursday)));
        await _h.App.AddSourceTextAsync("I will write the ADR on Thursday.", Ct);

        var cards = (await _h.App.GetPanelAsync(Ct)).Candidates;

        Assert.Equal(2, cards.Count);
        Assert.All(cards, card => Assert.Equal(FlyoutFolders.Other, card.Folder));
    }

    // One poll of the feed that reads one text from the source, from which the extraction proposes the step.
    private async Task ReadAsync(SourceKey source, string text, ExtractedStep step)
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            source,
            new Watermark("w1"),
            new SourceExcerpt(SourceKind.PrReview, _h.Time.GetUtcNow().AddMinutes(-5), "Azure DevOps pull request, thread 7", text))));
        _h.Extraction.Yields(Extracted.Plan(step));
        await _h.App.RunPollAsync(Ct);
    }
}
