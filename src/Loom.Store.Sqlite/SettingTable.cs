using Loom.Core;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// One owner's settings in the store (schema version 18): the table <c>setting</c>, one row per setting
/// the user set, its value as JSON text, and the record that the user's <c>loom.json</c> was imported, once. The store
/// keeps the text as given: what a value means, and whether it is one, is the daemon's to check. Each call opens its own
/// connection and transaction, bound to the owner like every session.
/// </summary>
/// <remarks>
/// A failure of the engine (a table missing, a file locked) is a <see cref="StoreOpenException"/> naming the settings: the
/// daemon then starts from <c>loom.json</c> and says why, where a store it cannot open at all stops it.
/// </remarks>
public sealed class SettingTable
{
    private readonly string _path;
    private readonly OwnerId _owner;

    internal SettingTable(string path, OwnerId owner)
    {
        _path = path;
        _owner = owner;
    }

    /// <summary>The owner's settings: the JSON text of each, by key, keys compared ignoring case as configuration keys are.</summary>
    /// <exception cref="StoreOpenException">The store cannot give its settings.</exception>
    public IReadOnlyDictionary<string, string> Read() => Run(sql =>
        sql.Query("SELECT key, value FROM setting WHERE owner_id = @owner ORDER BY key", r => (Key: r.GetString(0), Value: r.GetString(1)))
            .ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The first time only, stores <paramref name="values"/> (JSON text by key) and records that the import was made, from
    /// <paramref name="from"/>, in one transaction; true then. Recorded with no value at all when there was nothing to
    /// import. Afterwards it does nothing and answers false, whatever it is given.
    /// </summary>
    /// <exception cref="StoreOpenException">The store cannot give its settings.</exception>
    public bool ImportOnce(IReadOnlyDictionary<string, string> values, string from, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Run(sql =>
        {
            var recorded = sql.Execute(
                "INSERT INTO setting_import (owner_id, source, imported_at) VALUES (@owner, @source, @at) ON CONFLICT (owner_id) DO NOTHING",
                ("@source", from),
                ("@at", Codec.Instant(at)));
            if (recorded == 0)
            {
                return false;
            }

            foreach (var (key, value) in values)
            {
                Upsert(sql, key, value, at);
            }

            return true;
        });
    }

    /// <summary>Stores each value given (JSON text), and deletes the row of each key given null; one transaction.</summary>
    /// <exception cref="StoreOpenException">The store cannot give its settings.</exception>
    public void Save(IReadOnlyDictionary<string, string?> changes, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Run(sql =>
        {
            foreach (var (key, value) in changes)
            {
                if (value is null)
                {
                    sql.Execute("DELETE FROM setting WHERE owner_id = @owner AND key = @key", ("@key", key));
                }
                else
                {
                    Upsert(sql, key, value, at);
                }
            }

            return 0;
        });
    }

    /// <summary>Makes the owner's settings exactly <paramref name="values"/>: every other row is deleted; one transaction.</summary>
    /// <exception cref="StoreOpenException">The store cannot give its settings.</exception>
    public void ReplaceAll(IReadOnlyDictionary<string, string> values, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(values);
        Run(sql =>
        {
            sql.Execute("DELETE FROM setting WHERE owner_id = @owner");
            foreach (var (key, value) in values)
            {
                Upsert(sql, key, value, at);
            }

            return 0;
        });
    }

    // The key as last written, so that a key written in another case replaces the row rather than adding one.
    private static void Upsert(Sql sql, string key, string value, DateTimeOffset at) =>
        sql.Execute(
            """
            INSERT INTO setting (owner_id, key, value, changed_at) VALUES (@owner, @key, @value, @at)
            ON CONFLICT (owner_id, key) DO UPDATE SET key = excluded.key, value = excluded.value, changed_at = excluded.changed_at
            """,
            ("@key", key),
            ("@value", value),
            ("@at", Codec.Instant(at)));

    private T Run<T>(Func<Sql, T> work)
    {
        try
        {
            using var connection = SqliteStore.Connect(_path, SqliteOpenMode.ReadWrite);
            using var transaction = connection.BeginTransaction();
            var result = work(new Sql(connection, transaction, _owner));
            transaction.Commit();
            return result;
        }
        catch (SqliteException ex)
        {
            throw new StoreOpenException(
                StoreOpenFailure.Corrupt, $"The settings in the database {_path} cannot be read or written ({ex.Message}).", ex);
        }
    }
}
