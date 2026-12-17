namespace Loom.Host;

/// <summary>
/// The verbs of the daemon's executable: <c>open</c> opens the panel signed in
/// (<see cref="PanelOpener"/>), <c>add</c> writes something down in one line (<see cref="TerminalCapture"/>),
/// <c>setup</c> does the steps of an installation (<see cref="LoomSetup"/>). Without a
/// verb the executable is the daemon, and its arguments are configuration (<c>--Port=47900</c>, <c>Port=47900</c>,
/// <c>/Port 47900</c>), as they have always been.
/// </summary>
public static class LoomVerbs
{
    /// <summary>Opens the panel in the browser, signed in.</summary>
    public const string Open = "open";

    /// <summary>Writes something down in one line, or with <c>--preview</c> only prints what loom reads in it.</summary>
    public const string Add = "add";

    /// <summary>Does the steps of an installation: settings, start at login, Claude Code, start.</summary>
    public const string Setup = "setup";

    /// <summary>The exit code of a command line loom does not understand.</summary>
    public const int UsageExitCode = 2;

    /// <summary>
    /// The verb <paramref name="args"/> start with, or null when they start with none: a verb is a first argument that is
    /// a word, never a key of configuration, which starts with <c>-</c> or <c>/</c> or holds <c>=</c>.
    /// </summary>
    public static string? Of(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args is [var first, ..] && first.Length > 0 && char.IsAsciiLetter(first[0]) && !first.Contains('=', StringComparison.Ordinal)
            ? first
            : null;
    }

    /// <summary>Says that <paramref name="verb"/> is not one of loom's and how to call it; returns <see cref="UsageExitCode"/>.</summary>
    public static int Unknown(string verb, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);
        error.WriteLine($"loom does not know the command \"{verb}\".");
        return Usage(error);
    }

    /// <summary>Prints how to call the executable; returns <see cref="UsageExitCode"/>.</summary>
    public static int Usage(TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);
        error.WriteLine("Usage:");
        error.WriteLine("  Loom.Host                          runs the daemon; arguments are settings, for example --Port=47900");
        error.WriteLine("  Loom.Host open                     opens the panel in the browser, signed in");
        error.WriteLine("  Loom.Host add \"<line>\"             writes the line down and prints what loom read in it");
        error.WriteLine("  Loom.Host add --preview \"<line>\"   only prints what loom reads in the line");
        error.WriteLine("  Loom.Host setup                    sets loom up after unpacking it: your name and the provider, the start at");
        error.WriteLine("                                     login, Claude Code, then starts it. Options: --name \"<your name>\",");
        error.WriteLine("                                     --provider <provider>, --autostart, --no-autostart, --no-claude, --no-start");
        return UsageExitCode;
    }
}
