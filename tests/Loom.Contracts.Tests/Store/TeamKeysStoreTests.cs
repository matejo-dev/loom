using Loom.Core;
using Loom.Core.Intake;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The team keys on the real SQLite engine (schema version 28): one row per tracker id with
/// its last keys read, in the order the tracker gave them, and when they were read; a save replaces the row. One owner's only;
/// a restart is opening the same file again, which is what lets a restart claim at once.
/// </summary>
public sealed class TeamKeysStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset ReadAt = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private void Write(OwnerId owner, Action<Loom.Core.Storage.IStoreTransaction> write)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        write(tx);
        tx.Commit();
    }

    private TrackerTeamKeys? Read(OwnerId owner, string tracker)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        return tx.TeamKeys.Get(tracker);
    }

    [Fact]
    public void The_last_keys_read_of_a_tracker_are_read_back_after_a_restart_in_their_order_with_when_they_were_read()
    {
        Write(Dario, tx => tx.TeamKeys.Save(new TrackerTeamKeys("linear:example", ["OPS", "ABC"], ReadAt)));

        var back = Read(Dario, "linear:example");

        Assert.NotNull(back);
        Assert.Equal(("linear:example", ReadAt), (back.Tracker, back.ReadAt));
        Assert.Equal(["OPS", "ABC"], back.Keys);
    }

    [Fact]
    public void A_tracker_never_read_has_no_keys_and_a_save_replaces_the_last_keys()
    {
        Assert.Null(Read(Dario, "linear:example"));

        Write(Dario, tx => tx.TeamKeys.Save(new TrackerTeamKeys("linear:example", ["ABC", "OPS"], ReadAt)));
        Write(Dario, tx => tx.TeamKeys.Save(new TrackerTeamKeys("linear:example", ["OPS"], ReadAt.AddDays(1))));
        Write(Dario, tx => tx.TeamKeys.Save(new TrackerTeamKeys("linear:other", [], ReadAt)));

        Assert.Equal(["OPS"], Read(Dario, "linear:example")!.Keys);
        Assert.Equal(ReadAt.AddDays(1), Read(Dario, "linear:example")!.ReadAt);
        Assert.Empty(Read(Dario, "linear:other")!.Keys);
    }

    [Fact]
    public void One_owner_s_keys_are_not_another_s()
    {
        Write(Dario, tx => tx.TeamKeys.Save(new TrackerTeamKeys("linear:example", ["ABC"], ReadAt)));

        Assert.Null(Read(Anna, "linear:example"));
    }
}
