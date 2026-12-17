using Loom.Core.Intake;
using Loom.Core.Storage;

namespace Loom.Store.Sqlite;

/// <summary>
/// The last team keys read of each work tracker that has them: one row per tracker id, with
/// its owner. Schema version 28 adds its table.
/// </summary>
internal sealed class TeamKeysRepository(Sql sql) : ITeamKeysRepository
{
    public TrackerTeamKeys? Get(string tracker) =>
        sql.Query(
            "SELECT keys_json, read_at FROM tracker_team_keys WHERE owner_id = @owner AND tracker = @tracker",
            r => new TrackerTeamKeys(tracker, Codec.FromJson<string[]>(r.GetString(0)), Codec.Instant(r.GetString(1))),
            ("@tracker", tracker)).SingleOrDefault();

    public void Save(TrackerTeamKeys keys) =>
        sql.Execute(
            """
            INSERT INTO tracker_team_keys (owner_id, tracker, keys_json, read_at)
            VALUES (@owner, @tracker, @keys, @at)
            ON CONFLICT (owner_id, tracker) DO UPDATE SET keys_json = excluded.keys_json, read_at = excluded.read_at
            """,
            ("@tracker", keys.Tracker),
            ("@keys", Codec.ToJson(keys.Keys)),
            ("@at", Codec.Instant(keys.ReadAt)));
}
