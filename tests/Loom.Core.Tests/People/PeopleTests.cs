using Loom.Core.Application;
using Loom.Core.People;

namespace Loom.Core.Tests.People;

/// <summary>
/// Through the application: the user's own list of people, kept by the user in
/// the panel and through MCP: listed by alias, searched in alias, name and address, added, changed and removed; an alias is
/// one word, unique ignoring case, and an address is an e-mail address. A command refused changes nothing.
/// </summary>
public sealed class PeopleTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private async Task<(Person Ele, Person Capo, Person Sara)> ThreeAsync() => (
        await _h.App.AddPersonAsync("Ele", "Elena Rossi", "elena.rossi@example.com", Ct),
        await _h.App.AddPersonAsync("capo", "Marco Bianchi", "m.bianchi@example.com", Ct),
        await _h.App.AddPersonAsync("Sara", "Sara Galli", "sara.galli@example.com", Ct));

    [Fact]
    public async Task People_added_are_listed_by_alias_ignoring_case_each_as_given_with_outer_spaces_trimmed()
    {
        var added = await _h.App.AddPersonAsync("  Ele ", " Elena Rossi ", " elena.rossi@example.com ", Ct);
        await _h.App.AddPersonAsync("capo", "Marco Bianchi", "m.bianchi@example.com", Ct);
        await _h.App.AddPersonAsync("Sara", "Sara Galli", "sara.galli@example.com", Ct);

        Assert.Equal(("Ele", "Elena Rossi", "elena.rossi@example.com"), (added.Alias, added.Name, added.Address));
        Assert.Equal(["capo", "Ele", "Sara"], (await _h.App.ListPeopleAsync(null, Ct)).Select(p => p.Alias));
        Assert.Equal(added, (await _h.App.ListPeopleAsync(null, Ct))[1]);
    }

    [Theory]
    [InlineData("ROSSI", new[] { "Ele" })]
    [InlineData("ele", new[] { "Ele" })]
    [InlineData("m.b", new[] { "capo" })]
    [InlineData("example.com", new[] { "capo", "Ele", "Sara" })]
    [InlineData("", new[] { "capo", "Ele", "Sara" })]
    [InlineData("Luca", new string[0])]
    public async Task A_search_lists_the_people_whose_alias_name_or_address_contains_it_ignoring_case(string search, string[] aliases)
    {
        await ThreeAsync();

        Assert.Equal(aliases, (await _h.App.ListPeopleAsync(search, Ct)).Select(p => p.Alias));
    }

    [Fact]
    public async Task A_person_changed_keeps_what_was_not_given_and_a_person_removed_is_no_longer_listed()
    {
        var (ele, capo, _) = await ThreeAsync();

        var changed = await _h.App.EditPersonAsync(ele.Id, "Elena", null, "e.rossi@example.com", Ct);
        var removed = await _h.App.RemovePersonAsync(capo.Id, Ct);

        Assert.Equal(ele with { Alias = "Elena", Address = "e.rossi@example.com" }, changed);
        Assert.Equal(capo, removed);
        Assert.Equal([changed], await _h.App.ListPeopleAsync("rossi", Ct));
        Assert.Equal(["Elena", "Sara"], (await _h.App.ListPeopleAsync(null, Ct)).Select(p => p.Alias));
    }

    [Theory]
    [InlineData(" ", "Luca Moretti", "luca.moretti@example.com", "The alias is empty. Nothing was changed.")]
    [InlineData("Luca M", "Luca Moretti", "luca.moretti@example.com", "\"Luca M\" is not one word: an alias is the one word you type for the person. Nothing was changed.")]
    [InlineData("Luca", "", "luca.moretti@example.com", "The name is empty. Nothing was changed.")]
    [InlineData("Luca", "Luca Moretti", "luca.moretti", "\"luca.moretti\" is not an e-mail address. Nothing was changed.")]
    [InlineData("Luca", "Luca Moretti", "luca moretti@example.com", "\"luca moretti@example.com\" is not an e-mail address. Nothing was changed.")]
    [InlineData("SARA", "Sara Neri", "sara.neri@example.com", "Sara is already the alias of Sara Galli. Nothing was changed.")]
    public async Task A_person_that_is_not_one_word_unique_ignoring_case_with_a_name_and_an_address_is_refused(
        string alias, string name, string address, string reason)
    {
        await ThreeAsync();

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AddPersonAsync(alias, name, address, Ct));

        Assert.Equal(reason, refused.Message);
        Assert.Equal(3, (await _h.App.ListPeopleAsync(null, Ct)).Count);
    }

    [Fact]
    public async Task A_change_to_an_alias_taken_or_of_a_person_loom_does_not_have_is_refused_and_changes_nothing()
    {
        var (ele, _, _) = await ThreeAsync();

        var taken = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditPersonAsync(ele.Id, "Capo", null, null, Ct));
        var unknownEdit = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditPersonAsync(PersonId.New(), "Luca", null, null, Ct));
        var unknownRemove = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.RemovePersonAsync(PersonId.New(), Ct));

        Assert.Equal("capo is already the alias of Marco Bianchi. Nothing was changed.", taken.Message);
        Assert.Equal("loom has no such person. Nothing was changed.", unknownEdit.Message);
        Assert.Equal(unknownEdit.Message, unknownRemove.Message);
        Assert.Equal(ele, (await _h.App.ListPeopleAsync("Ele", Ct)).Single());
    }

    [Fact]
    public async Task Changing_a_person_to_its_own_alias_in_another_case_is_not_a_clash()
    {
        var (_, capo, _) = await ThreeAsync();

        var changed = await _h.App.EditPersonAsync(capo.Id, "Capo", null, null, Ct);

        Assert.Equal("Capo", changed.Alias);
    }
}
