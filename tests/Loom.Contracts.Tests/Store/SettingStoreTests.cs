using Loom.Core;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The settings in the store on the real SQLite engine: one row per setting the user set, its
/// value as JSON text, the import of <c>loom.json</c> recorded once, every row bound to its owner. A restart is opening the
/// same file again.
/// </summary>
public sealed class SettingStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Settings_saved_read_back_equal_after_a_restart_and_null_deletes_a_row()
    {
        var settings = SqliteStore.Open(DbPath).Settings(Dario);

        settings.Save(
            new Dictionary<string, string?>
            {
                ["StartOfDay"] = "\"08:30\"",
                ["PollIntervalMinutes"] = "20",
                ["DigestTimes"] = """["08:30","13:00"]""",
                ["Sources:Ado:Organization"] = "\"example-org\"",
            },
            T0);
        settings.Save(new Dictionary<string, string?> { ["Sources:Ado:Organization"] = null, ["StartOfDay"] = "\"07:45\"" }, T0.AddMinutes(1));

        var read = SqliteStore.Open(DbPath).Settings(Dario).Read();
        Assert.Equal(
            ["DigestTimes", "PollIntervalMinutes", "StartOfDay"],
            read.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("\"07:45\"", read["StartOfDay"]);
        Assert.Equal("20", read["PollIntervalMinutes"]);
        Assert.Equal("""["08:30","13:00"]""", read["DigestTimes"]);
        Assert.Equal("20", read["pollintervalminutes"]);
    }

    [Fact]
    public void One_owner_reads_none_of_another_owners_settings_nor_shares_their_import()
    {
        var store = SqliteStore.Open(DbPath);
        store.Settings(Dario).Save(new Dictionary<string, string?> { ["StartOfDay"] = "\"08:30\"" }, T0);
        Assert.True(store.Settings(Dario).ImportOnce(new Dictionary<string, string>(), "loom.json", T0));

        Assert.Empty(store.Settings(Anna).Read());
        Assert.True(store.Settings(Anna).ImportOnce(new Dictionary<string, string> { ["StartOfDay"] = "\"10:00\"" }, "loom.json", T0));
        Assert.Equal("\"08:30\"", store.Settings(Dario).Read()["StartOfDay"]);
        Assert.Equal("\"10:00\"", store.Settings(Anna).Read()["StartOfDay"]);
    }

    [Fact]
    public void The_import_is_made_once_and_recorded_even_with_nothing_to_import()
    {
        var store = SqliteStore.Open(DbPath);

        Assert.True(store.Settings(Dario).ImportOnce(new Dictionary<string, string>(), "/home/dario/.config/loom/loom.json", T0));
        Assert.False(store.Settings(Dario).ImportOnce(new Dictionary<string, string> { ["StartOfDay"] = "\"10:00\"" }, "loom.json", T0.AddDays(1)));

        Assert.Empty(SqliteStore.Open(DbPath).Settings(Dario).Read());
        using var connection = Connect(DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT owner_id, source FROM setting_import";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(("dario", "/home/dario/.config/loom/loom.json"), (reader.GetString(0), reader.GetString(1)));
        Assert.False(reader.Read());
    }

    [Fact]
    public void An_import_stores_every_value_given_and_a_later_save_changes_them()
    {
        var settings = SqliteStore.Open(DbPath).Settings(Dario);

        Assert.True(settings.ImportOnce(
            new Dictionary<string, string> { ["StartOfDay"] = "\"10:00\"", ["Sources:ClaudeCode:Enabled"] = "true" }, "loom.json", T0));
        settings.Save(new Dictionary<string, string?> { ["StartOfDay"] = "\"08:00\"" }, T0.AddHours(1));

        var read = settings.Read();
        Assert.Equal("\"08:00\"", read["StartOfDay"]);
        Assert.Equal("true", read["Sources:ClaudeCode:Enabled"]);
    }

    [Fact]
    public void Replacing_all_leaves_exactly_the_values_given()
    {
        var settings = SqliteStore.Open(DbPath).Settings(Dario);
        settings.Save(new Dictionary<string, string?> { ["StartOfDay"] = "\"9am\"", ["PollIntervalMinutes"] = "20" }, T0);

        settings.ReplaceAll(new Dictionary<string, string> { ["StartOfDay"] = "\"10:00\"", ["TimeZone"] = "\"UTC\"" }, T0.AddHours(1));

        var read = settings.Read();
        Assert.Equal(["StartOfDay", "TimeZone"], read.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("\"10:00\"", read["StartOfDay"]);
    }

    [Fact]
    public void A_key_is_one_row_whatever_its_case()
    {
        var settings = SqliteStore.Open(DbPath).Settings(Dario);

        settings.Save(new Dictionary<string, string?> { ["StartOfDay"] = "\"08:00\"" }, T0);
        settings.Save(new Dictionary<string, string?> { ["startofday"] = "\"09:15\"" }, T0);

        var read = Assert.Single(settings.Read());
        Assert.Equal("\"09:15\"", read.Value);
        settings.Save(new Dictionary<string, string?> { ["STARTOFDAY"] = null }, T0);
        Assert.Empty(settings.Read());
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
