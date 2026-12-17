using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Linear's settings as the daemon reads them at start:
/// <c>Sources:Linear:Route</c> is <c>none</c> by default, so no Linear tracker is registered; <c>key</c> or <c>connector</c>
/// builds one tracker, <c>linear:{workspace}</c>, which needs <c>Sources:Linear:Workspace</c>; the connector route's model is
/// <c>Operations:ReadLinear:Model</c>, by default the calendar read's; the key, <c>LinearApiKey</c>, never shows. Over the
/// shipped <c>appsettings.json</c>, as the daemon layers it; nothing is read from Linear.
/// </summary>
public sealed class LinearSettingsTests
{
    private const string OperationModelsKey = "Operations:ReadLinear:Model";
    private const string Key = "lin_api_fake-key-for-tests";

    private static readonly Dictionary<string, string?> KeyRoute = new()
    {
        [LinearSettings.RouteKey] = "key",
        [LinearSettings.WorkspaceKey] = "example",
        [LinearSettings.ApiKeySecret] = Key,
    };

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(values)
            .Build();

    private static LinearSettings Read(Dictionary<string, string?> values) => LinearSettings.Read(Configuration(values));

    private static Loom.Sources.Linear.LinearWorkTracker? Tracker(LinearSettings settings)
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var runner = new ClaudeCodeRunner(new NeverRun(), new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5));
        return settings.CreateWorkTracker(services.GetRequiredService<IHttpClientFactory>(), runner, Path.GetTempPath(), new FakeTimeProvider());
    }

    [Fact]
    public void With_no_route_set_there_is_no_linear_tracker()
    {
        var settings = Read([]);

        Assert.Equal(LinearRoute.None, settings.Route);
        Assert.Null(Tracker(settings));
    }

    [Theory]
    [InlineData("key", LinearRoute.Key)]
    [InlineData(" Connector ", LinearRoute.Connector)]
    [InlineData("NONE", LinearRoute.None)]
    public void The_route_is_read_ignoring_case_and_spaces(string written, LinearRoute route)
    {
        var settings = Read(new() { [LinearSettings.RouteKey] = written, [LinearSettings.WorkspaceKey] = "example" });

        Assert.Equal(route, settings.Route);
    }

    [Theory]
    [InlineData("key", false)]
    [InlineData("connector", true)]
    public void Either_route_builds_one_tracker_named_after_the_workspace_whose_lookups_cost_a_run_only_on_the_connector(string route, bool costsARun)
    {
        var settings = Read(new(KeyRoute) { [LinearSettings.RouteKey] = route });

        var tracker = Assert.IsType<Loom.Sources.Linear.LinearWorkTracker>(Tracker(settings));

        Assert.Equal(("linear:example", "Linear (example)"), (tracker.Id, tracker.DisplayName));
        Assert.False(tracker.Tracks("https://github.com/example-gh/planning"));
        Assert.Equal(costsARun, tracker.LookupsCostARun);
    }

    [Fact]
    public void The_key_route_with_no_key_still_builds_its_tracker_whose_reads_say_the_key_is_missing()
    {
        // The user chose the route, so its missing means is a failure the user sees, not a tracker silently left out.
        var settings = Read(new(KeyRoute) { [LinearSettings.ApiKeySecret] = null });

        Assert.Null(settings.Key);
        Assert.Equal("linear:example", Tracker(settings)?.Id);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("connector")]
    public void A_route_set_with_no_workspace_stops_the_daemon_naming_the_workspace_setting(string route)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { [LinearSettings.RouteKey] = route, [LinearSettings.WorkspaceKey] = " " }));

        Assert.Contains(LinearSettings.WorkspaceKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_route_not_among_the_three_stops_the_daemon_naming_them()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new(KeyRoute) { [LinearSettings.RouteKey] = "jira" }));

        Assert.Contains(LinearSettings.RouteKey, ex.Message, StringComparison.Ordinal);
        Assert.Contains("none, key or connector", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_connector_reads_run_on_operations_read_linear_model_by_default_the_calendar_reads_and_another_model_is_refused()
    {
        Assert.Equal("claude-haiku-5-5", Read(KeyRoute).Model);
        Assert.Equal("claude-haiku-5-5", Read(new(KeyRoute) { [OperationModelsKey] = "claude-haiku-5-5" }).Model);

        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new(KeyRoute) { [OperationModelsKey] = "claude-opus-5-5" }));

        Assert.Contains(OperationModelsKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_settings_never_print_the_key()
    {
        var settings = Read(KeyRoute);

        Assert.DoesNotContain(Key, settings.ToString(), StringComparison.Ordinal);
        Assert.Contains("example", settings.ToString(), StringComparison.Ordinal);
    }

    // A Claude Code that must never run: building a tracker reads nothing.
    private sealed class NeverRun : ICliProcess
    {
        public Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("building the Linear tracker started Claude Code");
    }
}
