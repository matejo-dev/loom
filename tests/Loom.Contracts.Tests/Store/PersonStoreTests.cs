using Loom.Core;
using Loom.Core.People;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The user's own list of people on the real SQLite engine: one <c>person</c>
/// row each (owner, id, alias, name, address), listed by alias ignoring case, changed and removed by id, one owner's only.
/// A restart is opening the same file again.
/// </summary>
public sealed class PersonStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");

    private static readonly Person Ele = new(PersonId.New(), "Ele", "Elena Rossi", "elena.rossi@example.com");
    private static readonly Person Capo = new(PersonId.New(), "capo", "Marco Bianchi", "m.bianchi@example.com");
    private static readonly Person Sara = new(PersonId.New(), "Sara", "Sara Galli", "sara.galli@example.com");

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private void Insert(OwnerId owner, params Person[] people)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        foreach (var person in people)
        {
            tx.People.Insert(person);
        }

        tx.Commit();
    }

    [Fact]
    public void People_read_back_equal_after_a_restart_by_id_and_listed_by_alias_ignoring_case()
    {
        Insert(Dario, Sara, Ele, Capo);

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = again.Begin();
        Assert.Equal([Capo, Ele, Sara], tx.People.List());
        Assert.Equal(Ele, tx.People.Get(Ele.Id));
        Assert.Null(tx.People.Get(PersonId.New()));
    }

    [Fact]
    public void A_person_updated_reads_back_changed_and_one_removed_is_gone_and_neither_twice()
    {
        Insert(Dario, Ele, Capo);
        var changed = Ele with { Alias = "Elena", Address = "e.rossi@example.com" };

        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            Assert.True(tx.People.Update(changed));
            Assert.True(tx.People.Remove(Capo.Id));
            Assert.False(tx.People.Remove(Capo.Id));
            Assert.False(tx.People.Update(Capo));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([changed], read.People.List());
    }

    [Fact]
    public void Another_owner_sees_changes_and_removes_none_of_the_users_people()
    {
        Insert(Dario, Ele);
        Insert(Anna, Sara);

        using (var store = SqliteStore.Open(DbPath).ForOwner(Anna))
        using (var tx = store.Begin())
        {
            Assert.Equal([Sara], tx.People.List());
            Assert.Null(tx.People.Get(Ele.Id));
            Assert.False(tx.People.Update(Ele with { Name = "Someone else" }));
            Assert.False(tx.People.Remove(Ele.Id));
            tx.Commit();
        }

        using var dario = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = dario.Begin();
        Assert.Equal([Ele], read.People.List());
    }

    [Fact]
    public void Two_owners_may_each_have_the_same_alias()
    {
        Insert(Dario, Ele);
        Insert(Anna, Ele with { Id = PersonId.New(), Address = "ele.altra@example.com" });

        using var anna = SqliteStore.Open(DbPath).ForOwner(Anna);
        using var tx = anna.Begin();
        Assert.Equal("ele.altra@example.com", Assert.Single(tx.People.List()).Address);
    }
}
