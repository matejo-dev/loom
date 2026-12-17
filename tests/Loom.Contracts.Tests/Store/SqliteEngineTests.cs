using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// Facts about the SQLite engine the store relies on, checked on every platform the gate runs.
/// FTS5 was verified only on Windows at first; this keeps the Linux native build honest.
/// </summary>
public sealed class SqliteEngineTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"loom-engine-{Guid.NewGuid():N}.db");

    [Fact]
    public void Fts5_matches_ignoring_diacritics_and_returns_a_snippet()
    {
        using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();

        Execute(connection, "CREATE VIRTUAL TABLE passage_fts USING fts5(text, tokenize = 'unicode61 remove_diacritics 2')");
        Execute(connection, "INSERT INTO passage_fts(text) VALUES ('Abbiamo deciso perché la retention resta a novanta giorni.')");
        Execute(connection, "INSERT INTO passage_fts(text) VALUES ('Unrelated passage about the release calendar.')");

        using var query = connection.CreateCommand();
        query.CommandText = "SELECT snippet(passage_fts, 0, '[', ']', '…', 8) FROM passage_fts WHERE passage_fts MATCH 'perche' ORDER BY bm25(passage_fts)";
        using var reader = query.ExecuteReader();

        Assert.True(reader.Read(), "FTS5 found no match for an accent-free query on an accented word");
        Assert.Contains("[perché]", reader.GetString(0), StringComparison.Ordinal);
        Assert.False(reader.Read(), "FTS5 matched a passage that does not contain the term");
    }

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
