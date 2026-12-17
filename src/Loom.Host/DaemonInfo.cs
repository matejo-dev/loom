namespace Loom.Host;

/// <summary>What the daemon knows about itself: its version and when it started.</summary>
public sealed record DaemonInfo(string Version, DateTimeOffset StartedAt);
