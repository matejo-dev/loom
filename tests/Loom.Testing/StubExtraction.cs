using Loom.Core.Extraction;

namespace Loom.Testing;

/// <summary>
/// The extraction stubbed at the level of its meaning: "given the extraction yields plan P".
/// Outcomes are handed out in order; when the queue is empty the fallback answers, and without a fallback the
/// test fails, because an extraction the test did not expect is a finding.
/// </summary>
public sealed class StubExtraction : IExtractOperation
{
    public const string PromptVersion = "stub-prompt-version";

    /// <summary>The model every ok answer of the stub reports having used.</summary>
    public const string Model = "stub-model";

    /// <summary>The provider every call of the stub's outcomes names.</summary>
    public const string Provider = "stub-provider";

    private readonly Queue<ExtractionOutcome> _queue = new();
    private readonly Queue<HeldExtraction> _held = new();
    private readonly List<ExtractionRequest> _requests = [];
    private readonly Lock _lock = new();

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<ExtractionRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Answers when the queue is empty; null means an unexpected call fails the test.</summary>
    public ExtractionOutcome? Fallback { get; set; }

    /// <summary>
    /// One call of the stub provider, billed per token, reporting the stub's model and fixed token counts, as each outcome
    /// of <see cref="Yields"/>, <see cref="Fails"/> and <see cref="AlwaysYields"/> carries it: one attempt, one call.
    /// </summary>
    public static ProviderCall Call(ExtractionStatus outcome) => new(Provider, ProviderBilling.PerToken, outcome, Model, 100, 20, 10, 30, null);

    /// <summary>The next extraction returns <paramref name="outcome"/> as given, its provider calls included.</summary>
    public StubExtraction Returns(ExtractionOutcome outcome) => Then(outcome);

    /// <summary>The next extraction yields this result.</summary>
    public StubExtraction Yields(ExtractionResult result) => Then(Ok(result));

    /// <summary>The next extraction ends with this failure status.</summary>
    public StubExtraction Fails(ExtractionStatus status) =>
        status == ExtractionStatus.Ok
            ? throw new ArgumentException("Use Yields for an ok outcome.", nameof(status))
            : Then(new ExtractionOutcome(status, null, PromptVersion, $"stubbed {status}") { Calls = [Call(status)] });

    /// <summary>Every extraction from now on yields this result, after the queued ones.</summary>
    public StubExtraction AlwaysYields(ExtractionResult result)
    {
        Fallback = Ok(result);
        return this;
    }

    /// <summary>
    /// The next call, once it arrives, waits until the test releases it before it answers: the test sees the
    /// extraction in progress. Holds are taken in order, one per call.
    /// </summary>
    public HeldExtraction HoldNext()
    {
        var held = new HeldExtraction();
        lock (_lock)
        {
            _held.Enqueue(held);
        }

        return held;
    }

    public Task<ExtractionOutcome> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken)
    {
        ExtractionOutcome outcome;
        HeldExtraction? held;
        lock (_lock)
        {
            _requests.Add(request);
            if (_queue.TryDequeue(out var next))
            {
                outcome = next;
            }
            else
            {
                outcome = Fallback
                    ?? throw new InvalidOperationException("The extraction was called but the test queued no outcome for it.");
            }

            _held.TryDequeue(out held);
        }

        return held is null ? Task.FromResult(outcome) : held.PassAsync(outcome, cancellationToken);
    }

    private static ExtractionOutcome Ok(ExtractionResult result) =>
        new(ExtractionStatus.Ok, result, PromptVersion, null, Model) { Calls = [Call(ExtractionStatus.Ok)] };

    private StubExtraction Then(ExtractionOutcome outcome)
    {
        lock (_lock)
        {
            _queue.Enqueue(outcome);
        }

        return this;
    }
}

/// <summary>Holds one extraction call in progress until the test releases it.</summary>
public sealed class HeldExtraction
{
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the held call has arrived and is waiting.</summary>
    public Task Arrived => _arrived.Task;

    /// <summary>Lets the held call answer.</summary>
    public void Release() => _released.TrySetResult();

    internal async Task<ExtractionOutcome> PassAsync(ExtractionOutcome outcome, CancellationToken cancellationToken)
    {
        _arrived.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken);
        return outcome;
    }
}
