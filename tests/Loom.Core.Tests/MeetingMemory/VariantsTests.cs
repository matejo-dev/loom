using Loom.Core.MeetingMemory;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The words one letter apart that a search also looks for,
/// a pure function of the core over the owner's words as the store answers them (lowercased, accents folded). For each term
/// of at least 4 characters, folded as the index folds it, every word one edit away: one character added, dropped or
/// replaced, or two adjacent ones swapped. Never a variant: a stop word, a word with a digit, a word that a one-word term
/// searched begins (the term itself, the term but for an accent, a word the term finds already as a prefix). Each term with
/// any in the terms' order, its words in ordinal order; a term with none is not listed. Each answer is written here as
/// "term: word word", one line per term listed.
/// </summary>
public sealed class VariantsTests
{
    private static string[] Lines(IReadOnlyList<TermVariants> variants) =>
        [.. variants.Select(v => $"{v.Term}: {string.Join(' ', v.Words)}")];

    public static TheoryData<string[], string[], string[]> Rows => new()
    {
        // One edit each way, in ordinal order: a swap (ldeger, ledegr), an insertion (leddger), a deletion (ledgr), a
        // substitution (lodger); two edits (kedgar, lodgr) and more (regdel) never.
        { ["ledger"], ["ldeger", "leddger", "ledegr", "ledgr", "lodger", "kedgar", "lodgr", "regdel"], ["ledger: ldeger leddger ledegr ledgr lodger"] },

        // Either spelling of the name adds the other.
        { ["mathias"], ["matias", "mathias", "sends"], ["mathias: matias"] },
        { ["matias"], ["matias", "mathias", "sends"], ["matias: mathias"] },

        // A term of 3 characters gets none; one of 4 does, a word of 3 characters included.
        { ["ram"], ["rem", "arm", "ra", "rams"], [] },
        { ["anno"], ["anni", "ann", "anno", "annoy", "nano"], ["anno: ann anni nano"] },

        // A stop word is never a variant, English or Italian.
        { ["theme"], ["them", "these", "thyme", "theme"], ["theme: thyme"] },
        { ["dalli"], ["dalla", "dalle", "dallo", "dalai"], ["dalli: dalai"] },

        // A term holding a digit gets none, and a word holding a digit is never one.
        { ["2026"], ["2025", "2027", "2016"], [] },
        { ["ledger"], ["l3dger", "ledger"], [] },

        // A term of the query is never a variant of another term; a word one edit from two terms is listed under each.
        { ["mathias", "matias"], ["mathias", "matias", "mattias", "matiasz", "mathiasz"], ["mathias: mattias", "matias: mattias"] },

        // A word that a term already begins is found already: "matias" does not add "matiasz", nor "ledger"
        // add "lodger" when "lodge" is a term too; "ledge" is one edit from both terms.
        { ["matias"], ["matiasz", "matiass"], [] },
        { ["ledger", "lodge"], ["lodger", "ledge"], ["ledger: ledge", "lodge: ledge"] },

        // A word that differs from its term only by an accent is the term as the index stores it; the term is compared folded,
        // so a word one edit from the folded term is a variant ("cafe", two edits from "caffè" as written) and a word the
        // folded term begins is found already ("caffes", "cittadino"). The term is listed as the query writes it.
        { ["caffè"], ["caffe", "cafe", "caffes", "caffa"], ["caffè: cafe caffa"] },
        { ["caffè"], ["caffe", "cafe", "caffes", "caffa"], ["caffè: cafe caffa"] },
        { ["città"], ["citta", "citte", "cittadino"], ["città: citte"] },

        // The length is the folded term's: "ciò" has 3 characters whether its accent is one character or a combining mark.
        { ["ciò"], ["cio", "cia", "ciao"], [] },
        { ["ciò"], ["cio", "cia", "ciao"], [] },

        // The terms in their order, a term with none not listed; each word once.
        { ["ledger", "export", "mathias"], ["lodger", "matias", "exports"], ["ledger: lodger", "mathias: matias"] },
        { ["ledger"], ["lodger", "ledgr", "lodger"], ["ledger: ledgr lodger"] },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_term_of_at_least_4_characters_adds_every_word_of_meeting_memory_one_edit_away_but_those_never_a_variant(
        string[] terms, string[] words, string[] expected)
    {
        Assert.Equal(expected, Lines(MeetingSearch.Variants(terms, words)));
    }

    // In recall, only the question's own terms are varied, and every term searched, the rewrite's included, finds what it
    // begins.
    public static TheoryData<string[], string[], string[], string[]> RecallRows => new()
    {
        // A word a term of the rewrite begins is found already: "lodger" of "lodge"; "ledgers" of the question's own "ledger".
        { ["ledger"], ["ledger", "lodge", "registro"], ["lodger", "ledgers", "lexger"], ["ledger: lexger"] },

        // A term of the rewrite that is the word itself, folded as the core folds a term.
        { ["ledger"], ["ledger", "lodger"], ["lodger"], [] },
        { ["ledger"], ["ledger", "lódge"], ["lodger"], [] },

        // A phrase of the rewrite finds a word only beside the others, so it does not find the word alone.
        { ["ledger"], ["ledger", "lodger fees"], ["lodger"], ["ledger: lodger"] },

        // The rewrite's terms are not varied: "matias" is one edit from the rewrite's "mathias", and is not added.
        { ["ledger"], ["ledger", "mathias"], ["lodger", "matias"], ["ledger: lodger"] },
    };

    [Theory]
    [MemberData(nameof(RecallRows))]
    public void In_recall_only_the_questions_own_terms_are_varied_and_a_word_any_term_searched_begins_is_never_a_variant(
        string[] terms, string[] searched, string[] words, string[] expected)
    {
        Assert.Equal(expected, Lines(MeetingSearch.Variants(terms, searched, words)));
    }
}
