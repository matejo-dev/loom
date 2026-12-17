using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using Loom.Shell.Windows.TrayApi;

namespace Loom.Shell.Windows;

internal static class Program
{
    /// <summary>
    /// The tray's entry point: one tray per Windows session (a named mutex); a second one exits at
    /// once. It takes no argument; its settings of its own are <c>DaemonPath</c>, the daemon it starts, and
    /// <c>QuickAddHotkey</c>, the shortcut that opens the capture box (DaemonFiles).
    /// </summary>
    [STAThread]
    private static void Main()
    {
        var log = new TrayLog(Path.Combine(DaemonFiles.DataDir(), "tray.log"), TimeProvider.System);
        using var single = new Mutex(initiallyOwned: true, @"Local\loom-tray", out var first);
        if (!first)
        {
            log.Write("Another tray runs in this Windows session: this one exits.");
            return;
        }

        log.Write(string.Create(
            CultureInfo.InvariantCulture,
            $"Tray started: version {Version()}, process {Environment.ProcessId}, {Uptime()} after Windows started."));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write($"Unhandled error, the tray stops: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => log.Write($"Unobserved task error: {e.Exception}");

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => log.Write($"Unhandled error on the window thread: {e.Exception}");

        // WPF's Fluent theme (Windows 11 look, light or dark as the system is). Not under
        // high contrast, where Windows' own high-contrast colours must win and the Fluent theme was reported to fail
        // (dotnet/wpf#10043). The API is still marked experimental (WPF0001) in .NET 10.
        if (!SystemParameters.HighContrast)
        {
#pragma warning disable WPF0001
            app.ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        }
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var iconStream = typeof(Program).Assembly.GetManifestResourceStream("loom-icon.ico")
            ?? throw new InvalidOperationException("The tray icon is not embedded.");
        using var icon = new System.Drawing.Icon(iconStream);

        TrayShell? shell = null;
        void Quit()
        {
            // Closed before the application, so that closing the window is not taken for the user's "dismissed".
            shell?.Dispose();
            app.Shutdown();
        }

        app.SessionEnding += (_, e) =>
        {
            log.Write($"Windows session ending ({e.ReasonSessionEnding}).");
            shell?.Dispose();
        };
        app.Startup += async (_, _) =>
        {
            shell = new TrayShell(new TrayClient(http, DaemonFiles.Read), icon, DaemonFiles.DaemonPath, Quit, DaemonFiles.QuickAddHotkey, log);
            await shell.StartAsync();
        };
        app.Run();
        shell?.Dispose();
        log.Write("Tray stopped.");
    }

    private static string Version() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    // Time since Windows started (sleep included), to tell a start at login from one by hand later.
    private static string Uptime()
    {
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return up.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)up.TotalHours} h {up.Minutes} min")
            : string.Create(CultureInfo.InvariantCulture, $"{up.Minutes} min {up.Seconds} s");
    }
}
