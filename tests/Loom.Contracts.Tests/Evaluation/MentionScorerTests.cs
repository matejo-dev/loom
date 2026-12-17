using Loom.Core.Mentions;
using Loom.Eval;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The scorer of mention matching: a run passes a case when its matches, as pairs
/// of a condition and a mention, equal the expected ones; order and quotes do not count; a pair answered and not expected
/// is a false match, which the threshold counts apart. No provider is called.
/// </summary>
public class MentionScorerTests
{
    private static ExpectedMatches Expected(params (string Condition, string Mention)[] pairs) =>
        new([.. pairs.Select(p => new ExpectedMatch(p.Condition, p.Mention, "the quote written in the case"))]);

    private static MentionMatch Match(string condition, string mention, string quote = "the quote the model chose") => new(condition, mention, quote);

    [Fact]
    public void The_expected_pairs_in_any_order_and_with_any_quotes_pass()
    {
        var (pass, outcome) = MentionScorer.Score(Expected(("c1", "m1"), ("c2", "m3")), [Match("c2", "m3"), Match("c1", "m1", "another quote")]);

        Assert.True(pass);
        Assert.Equal("ok", outcome);
    }

    [Fact]
    public void A_negative_case_passes_with_no_match_and_fails_as_a_false_match_with_one()
    {
        Assert.Equal((true, "ok"), MentionScorer.Score(Expected(), []));
        Assert.Equal((false, "false_match:c1/m1"), MentionScorer.Score(Expected(), [Match("c1", "m1")]));
    }

    [Fact]
    public void A_pair_expected_and_not_answered_is_missed_and_one_answered_and_not_expected_is_a_false_match()
    {
        var (pass, outcome) = MentionScorer.Score(Expected(("c1", "m1"), ("c2", "m3")), [Match("c1", "m1"), Match("c3", "m2")]);

        Assert.False(pass);
        Assert.Equal("missed:c2/m3 false_match:c3/m2", outcome);
    }

    [Fact]
    public void The_right_condition_with_the_wrong_mention_is_both_missed_and_a_false_match()
    {
        var (pass, outcome) = MentionScorer.Score(Expected(("c1", "m2")), [Match("c1", "m1")]);

        Assert.False(pass);
        Assert.Equal("missed:c1/m2 false_match:c1/m1", outcome);
    }

    [Fact]
    public void A_pair_answered_twice_counts_once()
    {
        Assert.Equal((true, "ok"), MentionScorer.Score(Expected(("c1", "m1")), [Match("c1", "m1"), Match("c1", "m1", "a second quote")]));
    }
}
