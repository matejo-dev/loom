using Loom.Core.Intake;
using Loom.Core.Suggesting;
using Loom.Testing;

namespace Loom.Core.Tests.Suggesting;

/// <summary>What the suggestion tests make the application hold, through the stubbed extraction, and how they read it back.</summary>
internal static class SuggestionWorld
{
    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>
    /// Pastes one text that the extraction reads as the suggestions <paramref name="texts"/>, and answers their ids in the
    /// order given. Each paste is a source of its own, so that the same text pasted again is a suggestion again.
    /// </summary>
    public static async Task<List<SuggestionId>> PastedAsync(CoreHarness h, params string[] texts)
    {
        h.Extraction.Yields(Extracted.With(suggestions: texts));
        await h.App.AddSourceTextAsync("Text " + Guid.NewGuid().ToString("N"), Ct);
        var open = (await h.App.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions;
        return [.. texts.Select(text => open.First(s => s.Text == text).Id)];
    }

    /// <summary>One suggestion pasted, as <see cref="PastedAsync"/> makes it.</summary>
    public static async Task<SuggestionId> OnePastedAsync(CoreHarness h, string text) => (await PastedAsync(h, text))[0];

    /// <summary>The panel's default view of the suggestions, as MCP reads it (nothing logged).</summary>
    public static Task<SuggestionList> DefaultAsync(CoreHarness h) => h.App.ListSuggestionsAsync(null, Ct);

    /// <summary>The suggestion of this id, as the listing of its state gives it, whatever the state.</summary>
    public static async Task<SuggestionView> OneAsync(CoreHarness h, SuggestionId id)
    {
        foreach (var state in Enum.GetValues<SuggestionState>())
        {
            if ((await h.App.ListSuggestionsAsync(state, Ct)).Suggestions.FirstOrDefault(s => s.Id == id) is { } found)
            {
                return found;
            }
        }

        throw new Xunit.Sdk.XunitException($"No listing holds the suggestion {id}.");
    }

    /// <summary>Ignores each suggestion, one minute after the one before, the clock moved first.</summary>
    public static async Task IgnoredAsync(CoreHarness h, IEnumerable<SuggestionId> ids)
    {
        foreach (var id in ids)
        {
            h.Time.Advance(TimeSpan.FromMinutes(1));
            await h.App.IgnoreSuggestionAsync(id, Ct);
        }
    }
}
