using Loom.Core;
using Loom.Core.People;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The user's own list of people (schema version 21): one <c>person</c> row each, changed and
/// deleted by id. The list is ordered here rather than in SQL, by alias ignoring case as the core compares aliases, since
/// SQLite's NOCASE folds ASCII letters only.
/// </summary>
internal sealed class PersonRepository(Sql sql) : IPersonRepository
{
    private const string Columns = "id, alias, name, address";

    public void Insert(Person person) => sql.Execute(
        "INSERT INTO person (owner_id, id, alias, name, address) VALUES (@owner, @id, @alias, @name, @address)",
        Parameters(person));

    public Person? Get(PersonId id) =>
        sql.Query($"SELECT {Columns} FROM person WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    public IReadOnlyList<Person> List() =>
    [
        .. sql.Query($"SELECT {Columns} FROM person WHERE owner_id = @owner", Read)
            .OrderBy(p => p.Alias, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Alias, StringComparer.Ordinal),
    ];

    public bool Update(Person person) => sql.Execute(
        "UPDATE person SET alias = @alias, name = @name, address = @address WHERE owner_id = @owner AND id = @id",
        Parameters(person)) == 1;

    public bool Remove(PersonId id) =>
        sql.Execute("DELETE FROM person WHERE owner_id = @owner AND id = @id", ("@id", id.ToString())) == 1;

    private static (string, object?)[] Parameters(Person person) =>
    [
        ("@id", person.Id.ToString()),
        ("@alias", person.Alias),
        ("@name", person.Name),
        ("@address", person.Address),
    ];

    private static Person Read(SqliteDataReader r) => new(PersonId.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3));
}
