using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Testing;

/// <summary>
/// The Answer recall operation stubbed at the level of its meaning: "given the
/// recall operation answers that the passage saying S shows the decision D". Each answer declared stands for every later call:
/// a call answers one finding for every passage it was sent whose text holds the words declared, quoting them, with the id
/// the call gave the passage; covered when there is a finding, not covered otherwise. The findings come latest meeting first,
/// as the operation's contract lists them. A queued failure answers the next call instead.
/// Every request is recorded, which is how a test sees what was sent and that nothing was called.
/// </summary>
public sealed class StubAnswerRecall : IAnswerRecallOperation
{
    public const string PromptVersion = "stub-recall-version";

    private readonly List<(string Says, string Decision, string Quote, bool Superseded)> _answers = [];
    private readonly Queue<RecallOutcome> _failures = new();
    private readonly List<RecallRequest> _requests = [];
    private readonly Lock _lock = new();

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<RecallRequest> Requests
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
    /// From now on, a passage sent whose text holds <paramref name="says"/> is answered as showing <paramref name="decision"/>,
    /// quoting <paramref name="quote"/>, or <paramref name="says"/> itself when none is given, superseded as given.
    /// </summary>
    public StubAnswerRecall Shows(string says, string decision, bool superseded = false, string? quote = null)
    {
        lock (_lock)
        {
            _answers.Add((says, decision, quote ?? says, superseded));
        }

        return this;
    }

    /// <summary>
    /// The next call ends with this failure status: bad output after the operation's two retries, three calls; a provider that
    /// cannot be reached, one call.
    /// </summary>
    public StubAnswerRecall Fails(ExtractionStatus status)
    {
        if (status == ExtractionStatus.Ok)
        {
            throw new ArgumentException("An answer declared with Shows is ok.", nameof(status));
        }

        var attempts = status == ExtractionStatus.Unavailable ? 1 : 3;
        lock (_lock)
        {
            _failures.Enqueue(new RecallOutcome(status, null, null, PromptVersion, $"stubbed {status}")
            {
                Calls = [.. Enumerable.Repeat(StubExtraction.Call(status), attempts)],
            });
        }

        return this;
    }

    public Task<RecallOutcome> AnswerAsync(RecallRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            _requests.Add(request);
            if (_failures.TryDequeue(out var failure))
            {
                return Task.FromResult(failure);
            }

            List<RecallFindingAnswer> findings =
            [
                .. from passage in request.Passages.OrderByDescending(p => p.Start)
                   from answer in _answers
                   where passage.Text.Contains(answer.Says, StringComparison.Ordinal)
                   select new RecallFindingAnswer(passage.Id, answer.Decision, answer.Quote, answer.Superseded),
            ];
            return Task.FromResult(new RecallOutcome(ExtractionStatus.Ok, findings.Count > 0, findings, PromptVersion, null, StubExtraction.Model)
            {
                Calls = [StubExtraction.Call(ExtractionStatus.Ok)],
            });
        }
    }
}
