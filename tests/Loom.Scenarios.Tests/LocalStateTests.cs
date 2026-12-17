using System.Text;
using System.Text.Json.Nodes;
using Loom.Host;

namespace Loom.Scenarios.Tests;

public sealed class LocalStateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "loom-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void A_second_instance_on_the_same_data_folder_cannot_start()
    {
        var lockFile = Path.Combine(_root, "data", "loom.lock");

        using var first = SingleInstanceLock.TryAcquire(lockFile);
        var second = SingleInstanceLock.TryAcquire(lockFile);

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void The_lock_is_free_again_once_the_first_instance_is_gone()
    {
        var lockFile = Path.Combine(_root, "data", "loom.lock");

        SingleInstanceLock.TryAcquire(lockFile)!.Dispose();
        using var again = SingleInstanceLock.TryAcquire(lockFile);

        Assert.NotNull(again);
    }

    [Fact]
    public void The_token_is_generated_once_and_kept_across_restarts()
    {
        var secrets = Path.Combine(_root, "config", "secrets.json");

        var first = LocalApiToken.LoadOrCreate(secrets);
        var second = LocalApiToken.LoadOrCreate(secrets);

        Assert.Equal(first, second);
        Assert.True(first.Length >= 43, "256 bits of randomness");
    }

    [Fact]
    public void The_secrets_file_is_readable_by_the_owner_only_on_Linux()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows; the gate runs this on Linux.");
            return;
        }

        var secrets = Path.Combine(_root, "config", "secrets.json");

        LocalApiToken.LoadOrCreate(secrets);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secrets));
    }
    // The configuration reads secrets.json ignoring the case of its keys, and so does the
    // token's lookup: a file holding "localApiToken" holds the token, and no second key is written beside it.
    [Fact]
    public void A_token_written_under_its_key_in_another_case_is_the_token_and_no_second_key_is_written()
    {
        var secrets = Path.Combine(_root, "config", "secrets.json");
        Directory.CreateDirectory(Path.GetDirectoryName(secrets)!);
        File.WriteAllText(secrets, """{ "localApiToken": "kept-token-0000000000000000000000000000000000000", "AdoPat": "not-a-real-pat" }""", new UTF8Encoding(false));

        var token = LocalApiToken.LoadOrCreate(secrets);

        Assert.Equal("kept-token-0000000000000000000000000000000000000", token);
        var keys = JsonNode.Parse(File.ReadAllText(secrets, Encoding.UTF8))!.AsObject();
        var kept = Assert.Single(keys, k => string.Equals(k.Key, LocalApiToken.Key, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("kept-token-0000000000000000000000000000000000000", kept.Value!.GetValue<string>());
        Assert.Equal("not-a-real-pat", keys["AdoPat"]!.GetValue<string>());
    }

    // On Linux the file is made readable by its owner only at every start, a token found
    // in it included, so that a file replaced by hand with a looser mode is tightened.
    [Fact]
    public void An_existing_secrets_file_with_a_looser_mode_is_made_readable_by_the_owner_only_at_start_on_Linux()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows; the gate runs this on Linux.");
            return;
        }

        var secrets = Path.Combine(_root, "config", "secrets.json");
        Directory.CreateDirectory(Path.GetDirectoryName(secrets)!);
        File.WriteAllText(secrets, """{ "LocalApiToken": "kept-token-0000000000000000000000000000000000000" }""", new UTF8Encoding(false));
        File.SetUnixFileMode(secrets, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var token = LocalApiToken.LoadOrCreate(secrets);

        Assert.Equal("kept-token-0000000000000000000000000000000000000", token);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secrets));
    }

}
