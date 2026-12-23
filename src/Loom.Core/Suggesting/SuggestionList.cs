using System.Text.Json;
using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Storage;

namespace Loom.Core.Suggesting;

/// <summary>
/// What a listing of the suggestions answers: the suggestions asked for,
/// newest first, and every type hidden now, with how many of its suggestions were ignored and since when it is hidden.
/// </summary>
public sealed record SuggestionList(IReadOnlyList<SuggestionView> Suggestions, IReadOnlyList<HiddenSuggestionType> Hidden);

/// <summary>One suggestion as the panel and MCP show it.</summary>
/// <param name="Id">The suggestion's id, which <c>ignore_suggestion</c> and <c>capture</c> take.</param>
/// <param name="Type">Its type, <c>&lt;source kind&gt;:note</c>.</param>
/// <param name="Label">Its type in words: the source kind in words, " · ", then "note" ("PR review · note").</param>
/// <param name="Text">The text, as the extraction returned it.</param>
/// <param name="SourceLine">Where it came from and when, written as a candidate's.</param>
/// <param name="CreatedAt">When loom stored it.</param>
/// <param name="Excerpt">The excerpt it was drawn from, which <c>list_analyses</c> takes.</param>
/// <param name="State">Open, acted on or ignored.</param>
/// <param name="AnsweredAt">When it was acted on or ignored; null while it is open.</param>
/// <param name="Plan">Acted on, the plan of the private item made of it; else null.</param>
public sealed record SuggestionView(
    SuggestionId Id,
    string Type,
    string Label,
    string Text,
    string SourceLine,
    DateTimeOffset CreatedAt,
    ExcerptId Excerpt,
    SuggestionState State,
    DateTimeOffset? AnsweredAt,
    PlanId? Plan);

/// <summary>A type hidden from the panel's default view.</summary>
/// <param name="Type">The type.</param>
/// <param name="Label">The type in words, as a suggestion's.</param>
/// <param name="Ignored">
/// How many of its suggestions were ignored since the later of its last acted suggestion and the last time the user showed
/// it again.
/// </param>
/// <param name="Since">When it became hidden: when the ignored suggestion that reached the setting was ignored.</param>
public sealed record HiddenSuggestionType(string Type, string Label, int Ignored, DateTimeOffset Since);

/// <summary>The suggestion types: their keys and their words.</summary>
public static class SuggestionTypes
{
    /// <summary>How many ignored suggestions of one type hide it, when the setting is not given.</summary>
    public const int DefaultHideAfterIgnored = 8;

    /// <summary>How old an open suggestion is when it is read as expired.</summary>
    public static readonly TimeSpan ExpiresAfter = TimeSpan.FromDays(14);

    /// <summary>
    /// The type of a suggestion the extraction returned from a source of <paramref name="kind"/>: the source kind as the
    /// extraction is told it, then <c>:note</c> (<c>pr_review:note</c>).
    /// </summary>
    public static string Note(SourceKind kind) => $"{JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString())}:note";

    /// <summary>
    /// The type of a suggestion made of a step of a source of <paramref name="kind"/>: the source
    /// kind, then the step's kind of work (<c>chat:send_message</c>).
    /// </summary>
    public static string Step(SourceKind kind, StepAction action) => $"{Name(kind)}:{Name(action)}";

    /// <summary>
    /// A type in words: the source kind in words, " · ", then "note" or the kind of work in
    /// words ("PR review · note"); a type loom does not know is shown as it is.
    /// </summary>
    public static string Label(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var colon = type.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return type;
        }

        var source = Enum.GetValues<SourceKind>().Where(k => Name(k) == type[..colon]).Select(SourceWords).FirstOrDefault();
        var rest = type[(colon + 1)..];
        var work = rest == "note"
            ? "note"
            : Enum.GetValues<StepAction>().Where(a => Name(a) == rest).Select(FlyoutBuilder.ActionWords).FirstOrDefault();
        return source is null || work is null ? type : $"{source} · {work}";
    }

    // A source kind in words, as a type's label begins; a kind with no words here is null, and its type is shown as it is.
    private static string? SourceWords(SourceKind kind) => kind switch
    {
        SourceKind.PrReview => "PR review",
        SourceKind.ClaudeSession => "Claude session",
        SourceKind.CodexSession => "Codex session",
        SourceKind.PastedText => "Pasted text",
        SourceKind.Transcript => "Transcript",
        SourceKind.WorkItem => "Work item",
        SourceKind.Chat => "Teams chat",
        SourceKind.SlackThread => "Slack thread",
        _ => null,
    };

    // An enum value as the extraction and the store write it: pasted_text, send_message.
    private static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
}

/// <summary>
/// The listings of the suggestions, read from one transaction: the default view, the
/// suggestions of one state, and the types hidden now.
/// </summary>
internal static class SuggestionListing
{
    /// <summary>
    /// The panel's default view: the open suggestions not expired (created at most 14 days before <paramref name="now"/>) and
    /// of no hidden type, newest first; and the hidden types.
    /// </summary>
    public static SuggestionList Default(IStoreTransaction tx, DateTimeOffset now, int hideAfter, LoomSettings settings)
    {
        var all = tx.Suggestions.List();
        var hidden = Hidden(all, tx.Suggestions.TypesShown(), hideAfter);
        var hiddenTypes = hidden.Select(h => h.Type).ToHashSet(StringComparer.Ordinal);
        var shown = all.Where(s => s.State == SuggestionState.Open && !Expired(s, now) && !hiddenTypes.Contains(s.Type));
        return new SuggestionList(Views(tx, NewestFirst(shown, s => s.CreatedAt), settings), hidden);
    }

    /// <summary>
    /// Every suggestion in <paramref name="state"/>, the expired ones and those of hidden types included: the open ones newest
    /// first, the answered ones latest answer first; and the hidden types.
    /// </summary>
    public static SuggestionList InState(IStoreTransaction tx, SuggestionState state, int hideAfter, LoomSettings settings)
    {
        var all = tx.Suggestions.List();
        var chosen = all.Where(s => s.State == state);
        var ordered = state == SuggestionState.Open ? NewestFirst(chosen, s => s.CreatedAt) : NewestFirst(chosen, s => s.AnsweredAt!.Value);
        return new SuggestionList(Views(tx, ordered, settings), Hidden(all, tx.Suggestions.TypesShown(), hideAfter));
    }

    /// <summary>
    /// The types hidden now, the one hidden last first: a type is hidden when, since the
    /// later of its last acted suggestion and the last time the user showed it again, at least <paramref name="hideAfter"/> of
    /// its suggestions were ignored. Each says how many were ignored since then, and since when it is hidden: when the
    /// suggestion that reached <paramref name="hideAfter"/> was ignored.
    /// </summary>
    public static IReadOnlyList<HiddenSuggestionType> Hidden(
        IReadOnlyList<Suggestion> all, IReadOnlyDictionary<string, DateTimeOffset> shownAgain, int hideAfter)
    {
        var threshold = Math.Max(1, hideAfter);
        List<HiddenSuggestionType> hidden = [];
        foreach (var type in all.GroupBy(s => s.Type, StringComparer.Ordinal))
        {
            // Only what was ignored strictly after the restart counts: an answer of the same instant came before it.
            var restart = type.Where(s => s.State == SuggestionState.Acted).Select(s => s.AnsweredAt).Max();
            if (shownAgain.TryGetValue(type.Key, out var shown) && (restart is null || shown > restart))
            {
                restart = shown;
            }

            List<DateTimeOffset> ignored =
            [
                .. type.Where(s => s.State == SuggestionState.Ignored && (restart is null || s.AnsweredAt > restart))
                    .Select(s => s.AnsweredAt!.Value)
                    .Order(),
            ];
            if (ignored.Count >= threshold)
            {
                hidden.Add(new HiddenSuggestionType(type.Key, SuggestionTypes.Label(type.Key), ignored.Count, ignored[threshold - 1]));
            }
        }

        return [.. hidden.OrderByDescending(h => h.Since)];
    }

    // Older than 14 days and still open: listed nowhere by default and counted nowhere. One created exactly 14 days
    // ago is not yet expired.
    private static bool Expired(Suggestion suggestion, DateTimeOffset now) => suggestion.CreatedAt < now - SuggestionTypes.ExpiresAfter;

    // Newest first by the instant given; among those of one instant, the one stored last first.
    private static List<Suggestion> NewestFirst(IEnumerable<Suggestion> suggestions, Func<Suggestion, DateTimeOffset> at) =>
    [
        .. suggestions.Select((s, stored) => (Suggestion: s, Stored: stored))
            .OrderByDescending(s => at(s.Suggestion))
            .ThenByDescending(s => s.Stored)
            .Select(s => s.Suggestion),
    ];

    private static List<SuggestionView> Views(IStoreTransaction tx, IReadOnlyList<Suggestion> suggestions, LoomSettings settings)
    {
        Dictionary<ExcerptId, Excerpt> excerpts = [];
        return
        [
            .. suggestions.Select(s =>
            {
                if (!excerpts.TryGetValue(s.Excerpt, out var excerpt))
                {
                    excerpt = tx.Excerpts.Get(s.Excerpt)!;
                    excerpts[s.Excerpt] = excerpt;
                }

                return new SuggestionView(
                    s.Id, s.Type, SuggestionTypes.Label(s.Type), s.Text, FlyoutBuilder.SourceLine(excerpt, isPrivate: false, settings),
                    s.CreatedAt, s.Excerpt, s.State, s.AnsweredAt, s.Plan);
            }),
        ];
    }
}
