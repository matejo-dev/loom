using Loom.Core.Intake;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// An origin never holds the credentials its remote's URL may carry, in any of the forms git accepts, and keeps the rest of
/// the URL as written, so that the work trackers still know the repository. The credentials here are invented.
/// </summary>
public sealed class GitOriginTests
{
    [Theory]
    [InlineData("https://dario:not-a-real-token@github.com/example/tools.git", "https://github.com/example/tools.git")]
    [InlineData("https://not-a-real-token@github.com/example/tools.git", "https://github.com/example/tools.git")]
    [InlineData("HTTPS://x-access-token:not-a-real-token@github.com/example/tools.git", "HTTPS://github.com/example/tools.git")]
    [InlineData("http://dario:not@real@git.example.com:8080/tools.git?a=b@c", "http://git.example.com:8080/tools.git?a=b@c")]
    [InlineData("https://dario:not-a-real-token@git.example.com", "https://git.example.com")]
    [InlineData("ssh://git:not-a-real-password@git.example.com/tools.git", "ssh://git@git.example.com/tools.git")]
    public void Credentials_in_the_url_are_taken_out(string written, string kept)
    {
        Assert.Equal(kept, new GitOrigin(written, "main").RemoteUrl);
        Assert.Equal(new GitOrigin(kept, "main"), new GitOrigin(written, "main"));
    }

    [Theory]
    [InlineData("https://github.com/example/tools.git")]
    [InlineData("https://git.example.com/team@home/tools.git")]
    [InlineData("ssh://git@github.com/example/tools.git")]
    [InlineData("git@github.com:example/tools.git")]
    [InlineData("/srv/git/tools.git")]
    [InlineData("C:/repos/tools")]
    public void A_url_with_no_credentials_stays_as_written(string url) =>
        Assert.Equal(url, new GitOrigin(url, null).RemoteUrl);
}
