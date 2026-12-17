using Loom.Cli.ClaudeCode;
using Loom.Sources.Linear;

namespace Loom.Host;

/// <summary>The route loom reads Linear by: <c>Sources:Linear:Route</c>.</summary>
public enum LinearRoute
{
    /// <summary>No Linear tracker (the default).</summary>
    None,

    /// <summary>A personal API key, <c>LinearApiKey</c> in <c>secrets.json</c>, over Linear's GraphQL API.</summary>
    Key,

    /// <summary>Claude Code's Linear connector, through the Claude Code runner.</summary>
    Connector,
}

/// <summary>
/// Where the daemon resolves Linear issues and reads their states,
/// from configuration: the route (<c>Sources:Linear:Route</c>: <c>none</c>, the default, <c>key</c> or <c>connector</c>), the
/// workspace's URL key (<c>Sources:Linear:Workspace</c>, required with a route), the key of the key route (<c>LinearApiKey</c>
/// in <c>secrets.json</c>, never shown) and the model of the connector route (<c>Operations:ReadLinear:Model</c>, by default
/// the calendar read's). Read at start; a change applies at restart.
/// </summary>
/// <param name="Route">The route.</param>
/// <param name="Workspace">The workspace's URL key; null with no route.</param>
/// <param name="Key">The personal API key; null when <c>secrets.json</c> has none.</param>
/// <param name="Model">The pinned model of every connector read.</param>
public sealed record LinearSettings(LinearRoute Route, string? Workspace, string? Key, string Model)
{
    /// <summary>The route's key in <c>loom.json</c>.</summary>
    public const string RouteKey = "Sources:Linear:Route";

    /// <summary>The workspace's key in <c>loom.json</c>.</summary>
    public const string WorkspaceKey = "Sources:Linear:Workspace";

    /// <summary>The key's name in <c>secrets.json</c>.</summary>
    public const string ApiKeySecret = "LinearApiKey";

    /// <summary>The name of the <see cref="HttpClient"/> Linear's GraphQL API is read through, from <c>IHttpClientFactory</c>.</summary>
    public const string HttpClientName = "loom-linear";

    /// <exception cref="DaemonConfigurationException">
    /// The route is not one of <c>none</c>, <c>key</c> or <c>connector</c>; a route is set with no workspace; or the model named
    /// is not one measured for the Linear read.
    /// </exception>
    public static LinearSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var (route, workspace) = ReadRoute(configuration);
        var model = OperationModels.Read(configuration, OperationModels.ReadLinearKey, OperationModels.ReadLinear,
            fallback: OperationModels.ReadCalendar[0].Value);
        var key = configuration[ApiKeySecret]?.Trim();
        return new LinearSettings(route, workspace, string.IsNullOrEmpty(key) ? null : key, model);
    }

    // The Settings tab uses the same check as startup, over the complete proposed configuration.
    internal static (LinearRoute Route, string? Workspace) ReadRoute(IConfiguration configuration)
    {
        var route = configuration[RouteKey]?.Trim().ToUpperInvariant() switch
        {
            null or "" or "NONE" => LinearRoute.None,
            "KEY" => LinearRoute.Key,
            "CONNECTOR" => LinearRoute.Connector,
            _ => throw new DaemonConfigurationException($"{RouteKey} must be none, key or connector."),
        };
        if (route == LinearRoute.None)
        {
            return (route, null);
        }

        var workspace = configuration[WorkspaceKey]?.Trim();
        return !string.IsNullOrEmpty(workspace) ? (route, workspace)
            : throw new DaemonConfigurationException($"Set {WorkspaceKey} to the workspace's URL key when {RouteKey} is key or connector.");
    }

    /// <summary>
    /// The Linear tracker these settings describe, over the key or the connector; null with the route <c>none</c>. With the key
    /// route and no key, the tracker is built and every read answers "not available", naming <c>LinearApiKey</c>.
    /// </summary>
    /// <param name="http">Gives the GraphQL client, <see cref="HttpClientName"/>.</param>
    /// <param name="runner">The one runner of every <c>claude -p</c> call.</param>
    /// <param name="projectsFolder">Claude Code's projects folder.</param>
    /// <param name="time">The clock of the wait before a retry.</param>
    public LinearWorkTracker? CreateWorkTracker(IHttpClientFactory http, ClaudeCodeRunner runner, string projectsFolder, TimeProvider time) =>
        Route switch
        {
            LinearRoute.Key => new LinearWorkTracker(Workspace!, new LinearGraphQl(new LinearKeyOptions(Key), () => http.CreateClient(HttpClientName), time)),
            LinearRoute.Connector => new LinearWorkTracker(Workspace!, new LinearConnector(runner, new LinearConnectorOptions(Model, projectsFolder))),
            _ => null,
        };

    // The key stays out of logs and messages that print the settings.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Route = ").Append(Route)
            .Append(", Workspace = ").Append(Workspace)
            .Append(", Key = ").Append(string.IsNullOrEmpty(Key) ? "(none)" : "***")
            .Append(", Model = ").Append(Model);
        return true;
    }
}
