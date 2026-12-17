using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The order of the cards waiting for an answer: in the digest and in the panel, candidates
/// newest first by when loom first saw them; <c>list_candidates</c> keeps its order, oldest first.
/// </summary>
public sealed class CandidateOrderTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task Candidates_are_listed_newest_first_by_when_loom_first_saw_them_in_the_digest_and_the_panel()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await _h.CandidateAsync(Extracted.Manual("Book the room"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var third = await _h.CandidateAsync(Extracted.Manual("Chase Luca"));
        PlanId[] newestFirst = [third.Id, second.Id, first.Id];

        var panel = await _h.App.GetPanelAsync(Ct);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);

        Assert.Equal(newestFirst, panel.Candidates.Select(c => c.Id));
        Assert.Equal(newestFirst, digest.Candidates.Select(c => c.Id));
        Assert.Equal([first.Id, second.Id, third.Id], (await _h.App.ListCandidatesAsync(Ct)).Select(p => p.Id));
    }
}
