using System.Text.RegularExpressions;
using Loom.Eval;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The mention corpus as the evaluation reads it, loaded from the copy the build
/// puts beside the tests: no provider is called. Its expected matches are written by hand; these
/// tests check that each expectation is well formed, not that it is right.
/// </summary>
public partial class MentionCorpusTests
{
    private const string User = "Dario Conti";

    private static MentionCorpus Mentions => MentionCorpus.Load("mentions", Path.Combine(AppContext.BaseDirectory, "corpus", "mentions", "cases.json"));

    private static Corpus Synthetic => Corpus.Load("synthetic", Path.Combine(AppContext.BaseDirectory, "corpus", "synthetic", "cases.json"));

    private static Corpus Pending => Corpus.Load("pending", Path.Combine(AppContext.BaseDirectory, "corpus", "pending", "cases.json"));

    [Fact]
    public void The_mention_corpus_holds_at_least_20_cases_negatives_among_them_and_cases_with_several_conditions_and_several_mentions()
    {
        var cases = Mentions.Cases;

        Assert.True(cases.Count >= 20, $"at least 20 cases are expected; {cases.Count} found");
        Assert.True(cases.Count(c => c.IsNegative) >= 8, "negatives: another subject, not yet, met only in part, another PR with the same words, and more");
        Assert.Contains(cases, c => c.Conditions.Count > 1 && c.Mentions.Count > 1);
        Assert.Contains(cases, c => c.Conditions.Count > 1 && c.Mentions.Count > 1 && c.Expected.Matches.Count < c.Conditions.Count);
        Assert.Contains(cases, c => c.Expected.Matches.GroupBy(m => m.Mention).Any(g => g.Count() > 1));
    }

    [Fact]
    public void Every_case_id_is_unique_across_the_mention_synthetic_and_pending_corpora()
    {
        var ids = Mentions.Cases.Select(c => c.Id).Concat(Synthetic.Cases.Select(c => c.Id)).Concat(Pending.Cases.Select(c => c.Id)).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(Mentions.Cases, c => Assert.Matches(CaseId(), c.Id));
    }

    [Fact]
    public void Within_a_case_ids_are_unique_and_every_expected_match_names_a_condition_and_a_mention_of_the_case_once()
    {
        Assert.All(Mentions.Cases, c =>
        {
            var conditions = c.Conditions.Select(x => x.Id).ToList();
            var mentions = c.Mentions.Select(x => x.Id).ToList();
            Assert.Equal(conditions.Count, conditions.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(mentions.Count, mentions.Distinct(StringComparer.Ordinal).Count());
            Assert.All(c.Expected.Matches, m =>
            {
                Assert.Contains(m.Condition, conditions);
                Assert.Contains(m.Mention, mentions);
            });
            var pairs = c.Expected.Matches.Select(m => (m.Condition, m.Mention)).ToList();
            Assert.Equal(pairs.Count, pairs.Distinct().Count());
        });
    }

    // The operation rejects a quote that is not in its mention: an expectation quoting other words would be
    // wrong, not the model.
    [Fact]
    public void Every_expected_evidence_is_a_verbatim_substring_of_its_own_mention()
    {
        Assert.All(Mentions.Cases, c => Assert.All(c.Expected.Matches, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Evidence), $"case {c.Id}: an empty quote");
            Assert.Contains(m.Evidence, c.Mentions.Single(x => x.Id == m.Mention).Text, StringComparison.Ordinal);
        }));
    }

    // What a feed reports as a mention: a comment naming the user in person, never the user's own.
    [Fact]
    public void Every_mention_names_the_user_in_person_and_none_is_written_by_the_user()
    {
        Assert.All(Mentions.Cases, c => Assert.All(c.Mentions, m =>
        {
            Assert.Contains("@" + User, m.Text, StringComparison.Ordinal);
            Assert.NotEqual(User, m.Author);
            Assert.False(string.IsNullOrWhiteSpace(m.Source), $"case {c.Id}: mention {m.Id} has no source");
        }));
        Assert.All(Mentions.Cases, c => Assert.All(c.Conditions, x =>
            Assert.False(string.IsNullOrWhiteSpace(x.Text) || string.IsNullOrWhiteSpace(x.Step) || string.IsNullOrWhiteSpace(x.Source), $"case {c.Id}: condition {x.Id} is incomplete")));
    }

    [Fact]
    public void Every_case_is_tagged_as_a_mention_case_and_only_with_mention_tags()
    {
        Assert.All(Mentions.Cases, c =>
        {
            Assert.Contains("mention-case", c.Tags ?? []);
            Assert.All(c.Tags ?? [], tag => Assert.StartsWith("mention-", tag, StringComparison.Ordinal));
        });
    }

    [GeneratedRegex(@"^M\d{2,}$")]
    private static partial Regex CaseId();
}
