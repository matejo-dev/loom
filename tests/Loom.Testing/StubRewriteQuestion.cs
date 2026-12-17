using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Testing;

/// <summary>
/// The Rewrite question operation stubbed at the level of its meaning: "given
/// the rewrite gives the terms T". The terms declared stand for every later call, as the model wrote them: the core normalises
/// them. With none declared a call answers ok with no term, which the real operation would call malformed: it stands for a
/// rewrite that adds nothing to the question's own terms. A queued failure answers the next call instead. Every request is
/// recorded, which is how a test sees what was sent and that nothing was called.
/// </summary>
public sealed class StubRewriteQuestion : IRewriteQuestionOperation
{
    public const string PromptVersion = "stub-rewrite-version";

    private readonly Queue<RewriteOutcome> _failures = new();
    private readonly List<RewriteRequest> _requests = [];
    private readonly Lock _lock = new();
    private IReadOnlyList<string> _terms = [];

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<RewriteRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>From now on, every call answers <paramref name="terms"/>, as written, in this order.</summary>
    public StubRewriteQuestion Gives(params string[] terms)
    {
        lock (_lock)
        {
            _terms = [.. terms];
        }

        return this;
    }

    /// <summary>
    /// The next call ends with this failure status: bad output after the operation's two retries, three calls; a provider that
    /// cannot be reached, one call.
    /// </summary>
    public StubRewriteQuestion Fails(ExtractionStatus status)
    {
        if (status == ExtractionStatus.Ok)
        {
            throw new ArgumentException("An answer declared with Gives is ok.", nameof(status));
        }

        var attempts = status == ExtractionStatus.Unavailable ? 1 : 3;
        lock (_lock)
        {
            _failures.Enqueue(new RewriteOutcome(status, null, PromptVersion, $"stubbed {status}")
            {
                Calls = [.. Enumerable.Repeat(StubExtraction.Call(status), attempts)],
            });
        }

        return this;
    }

    public Task<RewriteOutcome> RewriteAsync(RewriteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            _requests.Add(request);
            if (_failures.TryDequeue(out var failure))
            {
                return Task.FromResult(failure);
            }

            return Task.FromResult(new RewriteOutcome(ExtractionStatus.Ok, _terms, PromptVersion, null, StubExtraction.Model)
            {
                Calls = [StubExtraction.Call(ExtractionStatus.Ok)],
            });
        }
    }
}
