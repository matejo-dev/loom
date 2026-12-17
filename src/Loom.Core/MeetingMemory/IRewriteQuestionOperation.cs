using Loom.Core.Extraction;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The port through which <c>recall</c> asks for search terms before it searches: the Rewrite question operation, the fourth
/// operation, one call per <c>recall</c> of a question that is not blank.
/// It reads the question and the languages of meeting memory, never a passage nor anything else meeting memory holds, so it
/// cannot leak meeting content into the terms. Scenario tests fake it at the level of its meaning: "given the rewrite
/// gives the terms T".
/// </summary>
public interface IRewriteQuestionOperation
{
    Task<RewriteOutcome> RewriteAsync(RewriteRequest request, CancellationToken cancellationToken);
}

/// <summary>Everything one call reads: nothing of meeting memory.</summary>
/// <param name="Question">The question, as asked.</param>
/// <param name="Languages">The languages of meeting memory, by their English names: <see cref="MeetingSearch.Languages"/>.</param>
public sealed record RewriteRequest(string Question, IReadOnlyList<string> Languages);

/// <summary>
/// The outcome of one Rewrite question. <see cref="Terms"/> is set only when <see cref="Status"/> is
/// <see cref="ExtractionStatus.Ok"/>: an answer with no term, more than 12, or a term of more than three words is malformed,
/// so no unchecked list leaves the operation.
/// </summary>
/// <param name="Status">How the call ended, as every operation reports it.</param>
/// <param name="Terms">The terms as the model wrote them, in its order, or null when the status is not ok; the core normalises them.</param>
/// <param name="PromptVersion">The version of the prompt and schema that produced it.</param>
/// <param name="Detail">Why the call failed, for diagnostics; null when it succeeded.</param>
/// <param name="Model">The model the service reported, or null.</param>
public sealed record RewriteOutcome(
    ExtractionStatus Status,
    IReadOnlyList<string>? Terms,
    string PromptVersion,
    string? Detail,
    string? Model = null)
{
    /// <summary>The most terms an answer may hold.</summary>
    public const int MostTerms = 12;

    /// <summary>The most words a term may hold, counted as the white space between them separates them.</summary>
    public const int MostWords = 3;

    /// <summary>
    /// Every call made to the provider for this outcome, one per attempt in the order made, retries and attempts that were not
    /// ok included; empty when no provider was called.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}

/// <summary>
/// What the rewrite gave a <c>recall</c>: how it ended, and the terms it added to the
/// search, which <c>recall</c>'s <see cref="MeetingSearchResult.Terms"/> lists after the question's own.
/// </summary>
/// <param name="Status">How the rewrite ended; a recall is answered whatever it is.</param>
/// <param name="Terms">
/// The rewrite's terms the search used that the question's own terms did not already hold, normalised
/// (<see cref="MeetingSearch.RewriteTerms"/>), in the rewrite's order; empty when it failed.
/// </param>
/// <param name="Detail">Why the rewrite failed; null otherwise.</param>
public sealed record RecallRewrite(ExtractionStatus Status, IReadOnlyList<string> Terms, string? Detail);
