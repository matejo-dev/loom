using Loom.Core.Intake;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The reading of a reference text every work tracker shares: one
/// number or not, a PR named without a number or not. The forms built on them are each tracker's own.
/// </summary>
public sealed class ReferenceTextTests
{
    [Theory]
    [InlineData("PR 7001")]
    [InlineData("#12")]
    [InlineData("AB#4512")]
    [InlineData("work item 4512")]
    [InlineData("7001")]
    public void A_text_with_one_run_of_digits_holds_one_number(string text) =>
        Assert.True(ReferenceText.HoldsOneNumber(text));

    [Theory]
    [InlineData("PR 7001 and PR 7002")]
    [InlineData("v2 of PR 1301")]
    [InlineData("the PR")]
    [InlineData("Luca Moretti")]
    [InlineData("")]
    public void A_text_with_no_number_or_several_does_not_hold_one_number(string text) =>
        Assert.False(ReferenceText.HoldsOneNumber(text));

    [Theory]
    [InlineData("the PR")]
    [InlineData("the migration PR")]
    [InlineData("this pull request")]
    [InlineData("This Pull Request")]
    [InlineData("la PR")]
    public void A_pr_word_with_no_number_names_a_pr_without_a_number(string text) =>
        Assert.True(ReferenceText.NamesPullRequestWithoutNumber(text));

    [Theory]
    [InlineData("PR 1301")]
    [InlineData("the PR, v2")]
    [InlineData("the PRD")]
    [InlineData("the sprint review")]
    [InlineData("Luca Moretti")]
    [InlineData("#12")]
    public void A_text_with_a_number_or_without_the_pr_word_does_not_name_a_pr_without_a_number(string text) =>
        Assert.False(ReferenceText.NamesPullRequestWithoutNumber(text));
}
