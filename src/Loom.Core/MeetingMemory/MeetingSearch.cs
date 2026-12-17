using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Loom.Core.Storage;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The search over meeting memory built by code: the terms of a question, searched each
/// as a prefix, joined by OR, ranked by FTS5's <c>bm25</c>, over one owner's passages; the <see cref="Best"/> passages
/// found, each with the passage before and after it as context; the meetings found latest first with their decisions.
/// </summary>
/// <remarks>
/// The stop words are data fixed here, in code, never a setting nor a file the user edits; the logic is the implementation's.
/// </remarks>
public static class MeetingSearch
{
    /// <summary>How many passages a search keeps, best first, before their context is added.</summary>
    public const int Best = 8;

    /// <summary>
    /// The languages of meeting memory, by their English names, which the rewrite of a question gives terms in; the languages of <see cref="StopWords"/>.
    /// </summary>
    public static IReadOnlyList<string> Languages { get; } = ["English", "Italian"];

    /// <summary>
    /// The words a question is never searched by: English and Italian function words (articles, prepositions and their
    /// articulated forms, pronouns, conjunctions, question words, the forms of "be", "have" and "do"), lowercase, with and
    /// without their accent where Italian writes one. Compared with a question's words once these are lowercased.
    /// </summary>
    public static IReadOnlySet<string> StopWords { get; } = FrozenSet.ToFrozenSet(
    [
        // English.
        "a", "about", "above", "after", "again", "against", "all", "am", "an", "and", "any", "are", "as", "at", "be", "because",
        "been", "before", "being", "below", "between", "both", "but", "by", "can", "could", "did", "do", "does", "doing", "done",
        "down", "during", "each", "few", "for", "from", "further", "had", "has", "have", "having", "he", "her", "here", "hers",
        "herself", "him", "himself", "his", "how", "i", "if", "in", "into", "is", "it", "its", "itself", "just", "me", "more",
        "most", "my", "myself", "no", "nor", "not", "now", "of", "off", "on", "once", "only", "or", "other", "our", "ours",
        "ourselves", "out", "over", "own", "same", "she", "should", "so", "some", "such", "than", "that", "the", "their",
        "theirs", "them", "themselves", "then", "there", "these", "they", "this", "those", "through", "to", "too", "under",
        "until", "up", "us", "very", "was", "we", "were", "what", "when", "where", "which", "while", "who", "whom", "why",
        "will", "with", "would", "you", "your", "yours", "yourself", "yourselves",

        // Italian.
        "ad", "al", "allo", "ai", "agli", "all", "agl", "alla", "alle", "con", "col", "coi", "da", "dal", "dallo", "dai",
        "dagli", "dall", "dagl", "dalla", "dalle", "di", "del", "dello", "dei", "degli", "dell", "degl", "della", "delle",
        "nel", "nello", "nei", "negli", "nell", "negl", "nella", "nelle", "su", "sul", "sullo", "sui", "sugli", "sull", "sugl",
        "sulla", "sulle", "per", "tra", "fra", "contro", "io", "tu", "lui", "lei", "noi", "voi", "loro", "mio", "mia", "miei",
        "mie", "tuo", "tua", "tuoi", "tue", "suo", "sua", "suoi", "sue", "nostro", "nostra", "nostri", "nostre", "vostro",
        "vostra", "vostri", "vostre", "mi", "ti", "ci", "vi", "lo", "la", "li", "le", "gli", "ne", "il", "un", "uno", "una",
        "ma", "ed", "se", "perché", "perche", "anche", "come", "dov", "dove", "che", "chi", "cui", "non", "più", "piu",
        "quale", "quali", "quanto", "quanti", "quanta", "quante", "quello", "quelli", "quella", "quelle", "questo", "questi",
        "questa", "queste", "si", "cosa", "quando", "mentre", "poi", "già", "gia", "ancora", "sono", "sei", "è", "siamo",
        "siete", "era", "erano", "stato", "stata", "stati", "state", "essere", "ho", "hai", "ha", "abbiamo", "avete", "hanno",
        "avuto", "avere", "abbia", "fa", "fare",
    ]);

    /// <summary>
    /// The terms <paramref name="question"/> is searched by: its words, a word being a run of
    /// letters, digits and combining marks (so an apostrophe, a quote, an operator of FTS5 or any punctuation ends a word,
    /// and an accent written as a combining mark stays in its word); each lowercased with the invariant culture; less the
    /// words shorter than two characters and the <see cref="StopWords"/>; each once, in the order the question first writes
    /// it. Empty when no word is left: a question with no term finds nothing.
    /// </summary>
    /// <remarks>
    /// No Unicode normalisation: loom runs in invariant globalization mode, where Linux has no ICU to normalise with, and the
    /// index's tokenizer folds the accents anyway (<c>remove_diacritics 2</c>).
    /// </remarks>
    public static IReadOnlyList<string> Terms(string question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var terms = new List<string>();
        foreach (var word in Words(question))
        {
            if (!IsDropped(word) && !terms.Contains(word.Text, StringComparer.Ordinal))
            {
                terms.Add(word.Text);
            }
        }

        return terms;
    }

    /// <summary>
    /// The terms a rewrite's answer is searched by: each term split into words
    /// and lowercased as <see cref="Terms"/> splits a question; the stop words and the words shorter than two characters dropped
    /// at either end of the term, the words between kept in their order, since the index keeps every word and a phrase finds
    /// its words only next to each other; the words left joined by one space, a term of several words being searched as a
    /// phrase; a term left with no word dropped; each term once, in the rewrite's order.
    /// </summary>
    public static IReadOnlyList<string> RewriteTerms(IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var normalised = new List<string>();
        foreach (var term in terms)
        {
            var words = Words(term ?? string.Empty).ToList();
            var first = words.FindIndex(w => !IsDropped(w));
            if (first < 0)
            {
                continue;
            }

            var last = words.FindLastIndex(w => !IsDropped(w));
            var phrase = string.Join(' ', words.Skip(first).Take(last - first + 1).Select(w => w.Text));
            if (!normalised.Contains(phrase, StringComparer.Ordinal))
            {
                normalised.Add(phrase);
            }
        }

        return normalised;
    }

    /// <summary>
    /// The words of the owner's meeting memory one edit from each of <paramref name="terms"/> that a search also looks for,
    /// as <see cref="Variants(IReadOnlyList{string},
    /// IReadOnlyList{string}, IEnumerable{string})"/> chooses them when the terms varied are all the terms searched, as in
    /// <c>search_meetings</c>.
    /// </summary>
    /// <param name="terms">The query's own terms (<see cref="Terms"/>).</param>
    /// <param name="words">The owner's indexed words, as the store answers them (<see cref="IMeetingRepository.Words"/>).</param>
    public static IReadOnlyList<TermVariants> Variants(IReadOnlyList<string> terms, IEnumerable<string> words) =>
        Variants(terms, terms, words);

    /// <summary>
    /// The words of the owner's meeting memory one edit from each of <paramref name="terms"/> that a search also looks for:
    /// for each term of at least 4 characters and no digit,
    /// folded as the index folds it, every word of <paramref name="words"/> one insertion, deletion, substitution or swap of
    /// two adjacent characters from it, except a stop word, a word shorter than two characters, a word holding a digit and a
    /// word that a one-word term of <paramref name="searched"/> begins (the term itself, a word differing from it only by an
    /// accent and a word it already finds as a prefix included). Each term with any, in the terms' order, its words in ordinal
    /// order, each once; a term with none is not listed.
    /// </summary>
    /// <param name="terms">The terms varied: the query's own (<see cref="Terms"/>); in <c>recall</c>, never the rewrite's.</param>
    /// <param name="searched">Every term searched, <paramref name="terms"/> included; in <c>recall</c>, the rewrite's too.</param>
    /// <param name="words">The owner's indexed words, as the store answers them (<see cref="IMeetingRepository.Words"/>).</param>
    public static IReadOnlyList<TermVariants> Variants(IReadOnlyList<string> terms, IReadOnlyList<string> searched, IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(searched);
        ArgumentNullException.ThrowIfNull(words);
        var varied = terms
            .Select(term => (Term: term, Folded: Runes(Fold(term))))
            .Where(t => CanVary(t.Folded))
            .ToList();
        if (varied.Count == 0)
        {
            return [];
        }

        // A phrase finds a word only beside the others, so only a one-word term searched finds a word it begins.
        var found = searched.Where(t => !t.Contains(' ', StringComparison.Ordinal)).Select(Fold).ToList();
        var candidates = words
            .Distinct(StringComparer.Ordinal)
            .Where(w => !StopWords.Contains(w) && !found.Any(f => w.StartsWith(f, StringComparison.Ordinal)))
            .Select(w => (Word: w, Runes: Runes(w)))
            .Where(w => w.Runes.Length >= 2 && !w.Runes.Any(Rune.IsDigit))
            .ToList();
        var variants = new List<TermVariants>();
        foreach (var (term, folded) in varied)
        {
            List<string> added = [.. candidates.Where(c => OneEdit(folded, c.Runes)).Select(c => c.Word).Order(StringComparer.Ordinal)];
            if (added.Count > 0)
            {
                variants.Add(new TermVariants(term, added));
            }
        }

        return variants;
    }

    /// <summary>
    /// Searches one owner's meeting memory for <paramref name="question"/>: the store ranks the <see cref="Best"/> passages holding any term; each comes with the passage before
    /// and after it in its meeting as context, a passage found never repeated as another's context; the meetings latest start
    /// first, a meeting's passages by number, with every decision the meeting holds. Each meeting found comes with all its
    /// passages, which the recall request draws on.
    /// </summary>
    internal static MeetingSearchRead Find(IMeetingRepository meetings, string question) => Find(meetings, Terms(question));

    /// <summary>
    /// Searches one owner's meeting memory for <paramref name="terms"/>, as <see cref="Find(IMeetingRepository, string)"/>
    /// does for a question's, every term varied: <c>search_meetings</c>.
    /// </summary>
    internal static MeetingSearchRead Find(IMeetingRepository meetings, IReadOnlyList<string> terms) => Find(meetings, terms, terms);

    /// <summary>
    /// Searches one owner's meeting memory for <paramref name="terms"/>, as <see cref="Find(IMeetingRepository, string)"/>
    /// does for a question's: the terms already normalised, a term of several words searched as a phrase; the answer lists them as given. The words one edit from a term of <paramref name="varied"/> are searched too:
    /// the passages the terms match rank first, the <see cref="Best"/> of them by bm25,
    /// and the passages only a variant matches take the places left free, by their own bm25; the answer lists the variants.
    /// </summary>
    /// <param name="meetings">The owner's meeting memory.</param>
    /// <param name="terms">Every term searched: in <c>recall</c>, the question's own and the rewrite's.</param>
    /// <param name="varied">The terms whose variants are searched too: the question's own, never the rewrite's.</param>
    internal static MeetingSearchRead Find(IMeetingRepository meetings, IReadOnlyList<string> terms, IReadOnlyList<string> varied)
    {
        if (terms.Count == 0)
        {
            return new MeetingSearchRead(new MeetingSearchResult(terms, []), []);
        }

        // The owner's words are read only when a term can have a variant: a query of short terms costs no extra read.
        IReadOnlyList<TermVariants> variants = varied.Any(CanVary) ? Variants(varied, terms, meetings.Words()) : [];
        var ranked = Ranked(meetings, terms, variants)
            .GroupBy(hit => hit.Meeting)
            .ToDictionary(group => group.Key, group => group.Select(hit => hit.Passage.Number).ToHashSet());
        var found = new List<SearchedMeeting>();
        foreach (var (id, numbers) in ranked)
        {
            // The search and these reads share one transaction, so a meeting found is there; the guard keeps a repository that
            // answers otherwise from failing the search.
            if (meetings.Get(id) is not { } meeting)
            {
                continue;
            }

            var all = meetings.Passages(id);
            var passages = all
                .Where(p => numbers.Contains(p.Number) || numbers.Contains(p.Number - 1) || numbers.Contains(p.Number + 1))
                .Select(p => new FoundPassage(p.Number, p.Speaker, p.Offset, p.Text, Context: !numbers.Contains(p.Number)))
                .ToList();
            found.Add(new SearchedMeeting(
                new FoundMeeting(meeting.Id, meeting.Subject, meeting.Start, passages, meetings.Decisions(id)),
                meeting.AddedAt,
                all));
        }

        // Latest start first; of two meetings that started together, the one received later first, as list_meetings.
        found = [.. found.OrderByDescending(m => m.Found.Start.UtcTicks).ThenByDescending(m => m.AddedAt.UtcTicks)];
        return new MeetingSearchRead(new MeetingSearchResult(terms, [.. found.Select(m => m.Found)], variants), found);
    }

    // The closest first: the best passages the terms searched match, then, while places of the
    // Best are left, the passages only a variant matches, by bm25 among themselves. The second query asks for as many more as
    // the first found, since those it finds again are dropped; so a variant never pushes out a passage a term finds.
    private static List<PassageHit> Ranked(IMeetingRepository meetings, IReadOnlyList<string> terms, IReadOnlyList<TermVariants> variants)
    {
        var hits = meetings.Search(terms, Best).ToList();
        var free = Best - hits.Count;
        if (free <= 0 || variants.Count == 0)
        {
            return hits;
        }

        var words = variants.SelectMany(v => v.Words).Distinct(StringComparer.Ordinal).ToList();
        var seen = hits.Select(Key).ToHashSet();
        hits.AddRange(meetings.Search(words, Best + hits.Count).Where(hit => !seen.Contains(Key(hit))).Take(free));
        return hits;

        static (MeetingId, int) Key(PassageHit hit) => (hit.Meeting, hit.Passage.Number);
    }

    // The shortest term that has variants, in characters of the term folded.
    private const int MinimumVaried = 4;

    // Whether a term can have a variant: at least 4 characters once folded, and no digit.
    private static bool CanVary(string term) => CanVary(Runes(Fold(term)));

    private static bool CanVary(Rune[] folded) => folded.Length >= MinimumVaried && !folded.Any(Rune.IsDigit);

    private static Rune[] Runes(string text) => [.. text.EnumerateRunes()];

    // Whether a and b are one edit apart: one character inserted, dropped or replaced, or two adjacent characters swapped.
    // Equal sequences are not.
    private static bool OneEdit(Rune[] a, Rune[] b)
    {
        if (a.Length == b.Length)
        {
            var first = FirstDifference(a, b, 0);
            if (first < 0)
            {
                return false;
            }

            var second = FirstDifference(a, b, first + 1);
            if (second < 0)
            {
                return true;
            }

            return second == first + 1 && a[first] == b[second] && a[second] == b[first] && FirstDifference(a, b, second + 1) < 0;
        }

        var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
        if (longer.Length - shorter.Length != 1)
        {
            return false;
        }

        // Skip the first character that differs in the longer one; the rest must be the same.
        var at = FirstDifference(shorter, longer, 0);
        if (at < 0)
        {
            return true;
        }

        for (var i = at; i < shorter.Length; i++)
        {
            if (shorter[i] != longer[i + 1])
            {
                return false;
            }
        }

        return true;
    }

    // The first index from start where a and b differ within the shorter's length, or -1.
    private static int FirstDifference(Rune[] a, Rune[] b, int start)
    {
        var length = Math.Min(a.Length, b.Length);
        for (var i = start; i < length; i++)
        {
            if (a[i] != b[i])
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// A term folded as the index's tokenizer (<c>unicode61 remove_diacritics 2</c>) folds a word: lowercased with the invariant culture, each Latin letter the tokenizer folds replaced by its base
    /// letter, each combining accent it drops dropped; any other character kept as written. No Unicode normalisation, which
    /// invariant globalization mode lacks on Linux.
    /// </summary>
    private static string Fold(string term)
    {
        var lower = term.ToLowerInvariant();
        var folded = new StringBuilder(lower.Length);
        foreach (var c in lower)
        {
            if (DroppedMarks.Contains(c))
            {
                continue;
            }

            folded.Append(Folds.TryGetValue(c, out var bare) ? bare : c);
        }

        return folded.ToString();
    }

    // The letters of U+00C0 to U+024F the bundled SQLite's tokenizer folds, read from it (version 3.53.3), by
    // the base letter each becomes. Letters it keeps (ø, ł, đ, ß, æ, œ and the like) are not here.
    private static readonly FrozenDictionary<char, char> Folds = new Dictionary<string, char>
    {
        ["àáâãäåāăąǎǟǻȁȃȧ"] = 'a',
        ["çćĉċč"] = 'c',
        ["ď"] = 'd',
        ["èéêëēĕėęěȅȇȩ"] = 'e',
        ["ĝğġģǧǵ"] = 'g',
        ["ĥȟ"] = 'h',
        ["ìíîïĩīĭįİǐȉȋ"] = 'i',
        ["ĵǰ"] = 'j',
        ["ķǩ"] = 'k',
        ["ĺļľ"] = 'l',
        ["ñńņňǹ"] = 'n',
        ["òóôõöōŏőơǒǫǭȍȏȫȭȯȱ"] = 'o',
        ["ŕŗřȑȓ"] = 'r',
        ["śŝşšſș"] = 's',
        ["ţťț"] = 't',
        ["ùúûüũūŭůűųưǔǖǘǚǜȕȗ"] = 'u',
        ["ŵ"] = 'w',
        ["ýÿŷȳ"] = 'y',
        ["źżž"] = 'z',
    }.SelectMany(pair => pair.Key.Select(letter => KeyValuePair.Create(letter, pair.Value))).ToFrozenDictionary();

    // The combining accents (U+0300 to U+036F) the same tokenizer drops from a word, read from it on the same day; the others
    // of the block end a word there and are kept here as written.
    private static readonly FrozenSet<char> DroppedMarks = new[]
    {
        (0x0300, 0x0304), (0x0306, 0x030C), (0x030F, 0x030F), (0x0311, 0x0311), (0x031B, 0x031B), (0x0323, 0x0328),
        (0x032D, 0x032E), (0x0330, 0x0331),
    }.SelectMany(range => Enumerable.Range(range.Item1, range.Item2 - range.Item1 + 1)).Select(c => (char)c).ToFrozenSet();

    // A letter, a digit or a combining mark: an accent written apart from its letter stays in its word.
    private static bool IsWordRune(Rune rune) =>
        Rune.IsLetterOrDigit(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // The words of a text in its order, each lowercased with the invariant culture, with its length in Unicode scalar values.
    private static IEnumerable<Word> Words(string text)
    {
        var word = new StringBuilder();
        var runes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsWordRune(rune))
            {
                word.Append(rune.ToString());
                runes++;
                continue;
            }

            if (runes > 0)
            {
                yield return new Word(word.ToString().ToLowerInvariant(), runes);
            }

            word.Clear();
            runes = 0;
        }

        if (runes > 0)
        {
            yield return new Word(word.ToString().ToLowerInvariant(), runes);
        }
    }

    // A word a search never looks for on its own: shorter than two characters, or a stop word.
    private static bool IsDropped(Word word) => word.Runes < 2 || StopWords.Contains(word.Text);

    private readonly record struct Word(string Text, int Runes);
}

/// <summary>A search's answer with what the recall request needs beside it: each meeting found with all its passages.</summary>
/// <param name="Result">What <c>search_meetings</c> answers.</param>
/// <param name="Meetings">The meetings found, in the result's order.</param>
internal sealed record MeetingSearchRead(MeetingSearchResult Result, IReadOnlyList<SearchedMeeting> Meetings);

/// <summary>One meeting a search found.</summary>
/// <param name="Found">What the search answers of it.</param>
/// <param name="AddedAt">When loom received it, which orders two meetings that started together.</param>
/// <param name="All">Every passage of the meeting, by number.</param>
internal sealed record SearchedMeeting(FoundMeeting Found, DateTimeOffset AddedAt, IReadOnlyList<Passage> All);

/// <summary>
/// What a search of meeting memory found: the terms searched and the meetings found, latest
/// start first, each with the passages found and their context in the order of the meeting, and its decisions. No meeting
/// when nothing was found.
/// </summary>
/// <param name="Terms">The terms the question was searched by, as <see cref="MeetingSearch.Terms"/> gives them.</param>
/// <param name="Meetings">The meetings found, latest start first.</param>
/// <param name="Variants">
/// The words one edit from a term that the search also looked for, each term that has any in the
/// order of <paramref name="Terms"/>; none when null.
/// </param>
public sealed record MeetingSearchResult(
    IReadOnlyList<string> Terms, IReadOnlyList<FoundMeeting> Meetings, IReadOnlyList<TermVariants>? Variants = null)
{
    /// <summary>
    /// The words one edit from a term that the search also looked for, each term that has any in
    /// the order of <see cref="Terms"/>, its words as the index stores them; empty when there is none, never null.
    /// </summary>
    public IReadOnlyList<TermVariants> Variants { get; init; } = Variants ?? [];
}

/// <summary>The words one edit from a term that a search also looked for.</summary>
/// <param name="Term">The term of the query, as <see cref="MeetingSearch.Terms"/> gives it.</param>
/// <param name="Words">The words added for it, as the index stores them (lowercased, accents folded), in ordinal order.</param>
public sealed record TermVariants(string Term, IReadOnlyList<string> Words);

/// <summary>One meeting a search found, with what it found in it.</summary>
/// <param name="Id">The meeting.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it started, as given.</param>
/// <param name="Passages">
/// The passages found in it and the passage before and after each, by number, each once: a passage found is never repeated
/// as the context of its neighbour.
/// </param>
/// <param name="Decisions">Every decision the meeting holds, in the order they were added.</param>
public sealed record FoundMeeting(
    MeetingId Id,
    string Subject,
    DateTimeOffset Start,
    IReadOnlyList<FoundPassage> Passages,
    IReadOnlyList<MeetingDecision> Decisions);

/// <summary>One passage of a meeting a search found.</summary>
/// <param name="Number">Its number in the meeting, from 1.</param>
/// <param name="Speaker">Its speaker.</param>
/// <param name="Offset">How far into the meeting it started; null for plain lines.</param>
/// <param name="Text">What was said.</param>
/// <param name="Context">
/// True for the passage before or after a passage found, shown but not ranked and not counted among the
/// <see cref="MeetingSearch.Best"/>; false for a passage the search ranked.
/// </param>
public sealed record FoundPassage(int Number, string Speaker, TimeSpan? Offset, string Text, bool Context);

/// <summary>One passage the store's search ranked, best first.</summary>
/// <param name="Meeting">The meeting it belongs to.</param>
/// <param name="Passage">The passage.</param>
public sealed record PassageHit(MeetingId Meeting, Passage Passage);
