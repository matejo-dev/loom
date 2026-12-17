namespace Loom.Core.Tests.Intake;

/// <summary>What a poll leaves for the user to see.</summary>
public sealed class PollTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task The_status_says_when_the_last_poll_ended_and_nothing_before_the_first()
    {
        Assert.Null((await _h.App.GetStatusAsync(Ct)).LastPollAt);

        await _h.App.RunPollAsync(Ct);
        var first = _h.Time.GetUtcNow();
        Assert.Equal(first, (await _h.App.GetStatusAsync(Ct)).LastPollAt);

        _h.Time.Advance(TimeSpan.FromMinutes(15));
        await _h.App.RunPollAsync(Ct);
        Assert.Equal(first.AddMinutes(15), (await _h.App.GetStatusAsync(Ct)).LastPollAt);
    }
}
