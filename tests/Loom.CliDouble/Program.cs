using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// A stand-in for a command-line program, started by the process wrapper's tests (Loom.Contracts.Tests, Cli).
// The first argument picks what it does; everything it prints is UTF-8 JSON, so that tests compare values, not text.
//   args               prints the remaining arguments as a JSON array
//   stdin              prints standard input as a JSON string
//   env NAME...        prints an object of each NAME and its value, null when unset
//   cwd                prints the working directory and how many entries it holds
//   exit CODE TEXT     writes TEXT to standard error and exits with CODE
//   hang               never ends
//   hang-with-child    starts a child that hangs, prints the child's process id, then never ends
//   lines LINE...      prints each LINE on a line of its own, flushing after each, then never ends
//   close-stdin-with-child
//                      starts a child that hangs, prints its own process id and the child's as a JSON array, then
//                      closes its standard input without reading it and never ends: a program that stops reading its
//                      input early, so that a caller still writing to it fails
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

switch (args[0])
{
    case "args":
        Console.Out.Write(JsonSerializer.Serialize(args[1..]));
        return 0;

    case "stdin":
        Console.Out.Write(JsonSerializer.Serialize(await Console.In.ReadToEndAsync()));
        return 0;

    case "env":
        Console.Out.Write(JsonSerializer.Serialize(args[1..].ToDictionary(n => n, Environment.GetEnvironmentVariable)));
        return 0;

    case "cwd":
        var cwd = Directory.GetCurrentDirectory();
        Console.Out.Write(JsonSerializer.Serialize(new { cwd, entries = Directory.EnumerateFileSystemEntries(cwd).Count() }));
        return 0;

    case "exit":
        await Console.Error.WriteAsync(args[2]);
        return int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);

    case "hang":
        Hang();
        return 0;

    case "lines":
        foreach (var line in args[1..])
        {
            await Console.Out.WriteLineAsync(line);
            await Console.Out.FlushAsync();
        }

        Hang();
        return 0;

    case "hang-with-child":
        var self = typeof(Program).Assembly.Location;
        var child = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        child.ArgumentList.Add(self);
        child.ArgumentList.Add("hang");
        using (var started = Process.Start(child)!)
        {
            Console.Out.Write(JsonSerializer.Serialize(started.Id));
            Console.Out.Flush();
        }

        Hang();
        return 0;

    case "close-stdin-with-child":
        // Its standard input kept from the child, so that closing it here closes the pipe's last reader.
        StandardInput.KeepFromChildren();
        var program = typeof(Program).Assembly.Location;
        var hanging = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true };
        hanging.ArgumentList.Add(program);
        hanging.ArgumentList.Add("hang");
        using (var started = Process.Start(hanging)!)
        {
            Console.Out.Write(JsonSerializer.Serialize(new[] { Environment.ProcessId, started.Id }));
            Console.Out.Flush();
        }

        StandardInput.Close();
        Hang();
        return 0;

    default:
        await Console.Error.WriteAsync("unknown mode " + args[0]);
        return 64;
}

static void Hang() => new ManualResetEventSlim().Wait();

// This program's standard input, a pipe when a test starts it: closed for good, which .NET's own Console never does.
internal static class StandardInput
{
    private const int StdInputHandle = -10;
    private const uint HandleFlagInherit = 1;

    /// <summary>On Windows, a child inherits every inheritable handle: the pipe's read end is made not one.</summary>
    public static void KeepFromChildren()
    {
        // On Linux a child's standard input replaces descriptor 0, and the runtime's own copy of it is closed on exec, so the
        // pipe does not reach the child.
        if (OperatingSystem.IsWindows() && !SetHandleInformation(GetStdHandle(StdInputHandle), HandleFlagInherit, 0))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Closes the pipe's read end: a writer still writing to it fails.</summary>
    public static void Close()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CloseHandle(GetStdHandle(StdInputHandle)))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            return;
        }

        // Every descriptor on the pipe, not descriptor 0 alone: the .NET runtime keeps a copy of its standard input from
        // its start (seen on Linux in the gate's image: descriptor 5 on the same pipe, before any Console
        // call), and a pipe's read end stays open while one descriptor holds it. Each is owned by a stream, so that
        // disposing the stream closes it.
        var pipe = new FileInfo("/proc/self/fd/0").LinkTarget;
        var copies = Directory.GetFiles("/proc/self/fd")
            .Where(fd => new FileInfo(fd).LinkTarget == pipe)
            .Select(Path.GetFileName)
            .ToList();
        foreach (var fd in copies)
        {
            using var input = new AnonymousPipeClientStream(PipeDirection.In, fd!);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
