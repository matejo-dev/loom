using Loom.Core.Extraction;
using Loom.Core.Mentions;

namespace Loom.Testing;

/// <summary>
/// The match operation stubbed at the level of its meaning: "given the match pairs the
/// condition C with the mention saying M". Each pairing stands for every later call: a call answers with one match for
/// every condition and mention it was sent that a pairing names, quoting the words given, with the ids the call gave
/// them. A queued failure answers the next call instead. Every request is recorded, which is how a test sees what was
/// checked and that nothing was called.
/// </summary>
public sealed class StubMentionMatch : IMatchMentionsOperation
{
    public const string PromptVersion = "stub-match-version";

    private readonly List<(string Condition, string Says, string Quote)> _pairings = [];
    private readonly Queue<MentionMatchOutcome> _failures = new();
    private readonly List<MentionMatchRequest> _requests = [];
    private readonly Lock _lock = new();

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<MentionMatchRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>
    /// From now on, a call sent the condition <paramref name="condition"/> (its exact text) and a mention whose text holds
    /// <paramref name="says"/> answers that the mention says the condition happened, quoting <paramref name="quote"/>, or
    /// <paramref name="says"/> itself when none is given.
    /// </summary>
    public StubMentionMatch Pairs(string condition, string says, string? quote = null)
    {
        lock (_lock)
        {
            _pairings.Add((condition, says, quote ?? says));
        }

        return this;
    }

    /// <summary>
    /// The next call ends with this failure status: bad output after the operation's two retries, three calls; a provider
    /// that cannot be reached, one call.
    /// </summary>
    public StubMentionMatch Fails(ExtractionStatus status)
    {
        if (status == ExtractionStatus.Ok)
        {
            throw new ArgumentException("A pairing answers ok.", nameof(status));
        }

        var attempts = status == ExtractionStatus.Unavailable ? 1 : 3;
        lock (_lock)
        {
            _failures.Enqueue(new MentionMatchOutcome(status, null, PromptVersion, $"stubbed {status}")
            {
                Calls = [.. Enumerable.Repeat(StubExtraction.Call(status), attempts)],
            });
        }

        return this;
    }

    public Task<MentionMatchOutcome> MatchAsync(MentionMatchRequest request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _requests.Add(request);
            if (_failures.TryDequeue(out var failure))
            {
                return Task.FromResult(failure);
            }

            List<MentionMatch> matches =
            [
                .. from condition in request.Conditions
                   from mention in request.Mentions
                   from pairing in _pairings
                   where string.Equals(pairing.Condition, condition.Text, StringComparison.Ordinal)
                       && mention.Text.Contains(pairing.Says, StringComparison.Ordinal)
                   select new MentionMatch(condition.Id, mention.Id, pairing.Quote),
            ];
            return Task.FromResult(new MentionMatchOutcome(ExtractionStatus.Ok, [.. matches.Distinct()], PromptVersion, null, StubExtraction.Model)
            {
                Calls = [StubExtraction.Call(ExtractionStatus.Ok)],
            });
        }
    }
}
