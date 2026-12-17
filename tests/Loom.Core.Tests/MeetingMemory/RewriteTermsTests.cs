using Loom.Core.MeetingMemory;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The terms a rewrite's answer is searched by: each term split into words and lowercased as
/// the search splits a question (<see cref="MeetingSearch.Terms"/>); a term whose words are all stop words or one letter long is
/// dropped, not an error; a phrase keeps its other words in their order. Stop words and one-letter words go only at either end
/// of a phrase: the index keeps every word, and a phrase finds its words only next to each other.
/// </summary>
public sealed class RewriteTermsTests
{
    public static TheoryData<string[], string[]> Normalised => new()
    {
        // Lowercased with the invariant culture, a phrase kept whole.
        { ["Data Retention", "RETENTION"], ["data retention", "retention"] },

        // Each term once, in the rewrite's order.
        { ["retention", "Retention", "badge photos", "retention"], ["retention", "badge photos"] },

        // Stop words and one-letter words at either end of a phrase are dropped; between its words they stay.
        { ["the retention", "retention of the", "piano B"], ["retention", "piano"] },
        { ["politica di conservazione", "badge dei visitatori"], ["politica di conservazione", "badge dei visitatori"] },

        // A term of stop words, of one letter or of no word is dropped.
        { ["of the", "di", "x", "a", "", "   ", "?!"], [] },

        // Split as a question: an apostrophe, a hyphen or FTS5's syntax ends a word; the words left are joined by one space.
        { ["dell'export", "L’export", "badge-photos", "\"retention\"*", "  data   retention  "], ["export", "badge photos", "retention", "data retention"] },

        // Accents are kept as written: the index folds them.
        { ["qualità del dato", "Città"], ["qualità del dato", "città"] },
    };

    [Theory]
    [MemberData(nameof(Normalised))]
    public void A_rewrites_terms_are_split_and_lowercased_as_a_question_stop_words_dropped_at_the_ends_of_a_phrase_each_once(string[] terms, string[] expected)
    {
        Assert.Equal(expected, MeetingSearch.RewriteTerms(terms));
    }

    [Fact]
    public void A_one_word_term_is_what_the_question_split_would_make_of_it()
    {
        foreach (var word in new[] { "Retention", "conservazione", "Q3", "qualità", "export's" })
        {
            Assert.Equal(MeetingSearch.Terms(word), MeetingSearch.RewriteTerms([word]));
        }
    }

    [Fact]
    public void The_languages_of_meeting_memory_are_english_and_italian()
    {
        Assert.Equal(["English", "Italian"], MeetingSearch.Languages);
    }
}
