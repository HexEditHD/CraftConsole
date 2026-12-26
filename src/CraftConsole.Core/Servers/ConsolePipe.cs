using System.Diagnostics;
using System.Text;

namespace CraftConsole.Core.Servers;

/// <summary>
/// A console input that outlives the panel. Normally the pipe a server reads its commands
/// from closes with the panel that created it. Here the server holds the writing end of its
/// own pipe as well, which keeps it open, and a later panel reaches it through the server's
/// process: /proc on Linux, its handle table on Windows.
/// </summary>
internal static class ConsolePipe
{
    private const string Shell = "/bin/sh";

    // Reopens stdin for reading and writing, then becomes the server: same pid, no shell left over.
    private const string Script = "exec 0<>/proc/self/fd/0; exec \\\"$0\\\" \\\"$@\\\"";

    /// <summary>Starts a process that keeps its own input open.</summary>
    public static void Start(System.Diagnostics.Process process)
    {
        if (OperatingSystem.IsLinux()) ReopenInput(process.StartInfo);
        process.Start();
        if (OperatingSystem.IsWindows()) WindowsConsolePipe.LeaveOpen(process);
    }

    private static void ReopenInput(ProcessStartInfo start)
    {
        if (!File.Exists(Shell) || !Directory.Exists("/proc/self/fd")) return;

        // Left as it was when the executable can't be found, so the launch fails with the usual error
        // instead of the shell starting successfully and failing afterwards.
        if (FindExecutable(start.FileName) is not { } executable) return;

        start.Arguments = $"-c \"{Script}\" {Quote(executable)} {start.Arguments}";
        start.FileName = Shell;
    }

    /// <summary>
    /// The input of a server someone else launched, or null when nothing would read what is written:
    /// it has been closed, it is a terminal, or it closes with whoever started the server.
    /// </summary>
    public static FileStream? TryOpen(int pid)
    {
        if (OperatingSystem.IsWindows()) return WindowsConsolePipe.TryOpen(pid);
        if (!OperatingSystem.IsLinux()) return null;

        var input = $"/proc/{pid}/fd/0";
        try
        {
            // Devices: a terminal would print the command rather than receive it.
            if (JavaProcessInspector.ReadLink(input) is not { } target || target.StartsWith("/dev/")) return null;
            if (!IsReadWrite(pid)) return null;

            var stream = new FileStream(input, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            if (!stream.CanSeek) return stream; // a pipe, not a regular file
            stream.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static async Task WriteLineAsync(FileStream pipe, string command, CancellationToken ct)
        => await pipe.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), ct);

    private static bool IsReadWrite(int pid)
    {
        const int accessMode = 3, readWrite = 2;
        var flags = File.ReadLines($"/proc/{pid}/fdinfo/0").First(l => l.StartsWith("flags:"))["flags:".Length..];
        return (Convert.ToInt32(flags.Trim(), 8) & accessMode) == readWrite;
    }

    private static string? FindExecutable(string name)
    {
        if (Path.IsPathRooted(name)) return IsExecutable(name) ? name : null;
        if (name.Contains('/')) return null;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
            .Where(Path.IsPathRooted)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(IsExecutable);
    }

    private static bool IsExecutable(string path)
        => !OperatingSystem.IsWindows() && File.Exists(path)
           && (File.GetUnixFileMode(path)
               & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    /// <summary>One argument, in the quoting ProcessStartInfo.Arguments expects.</summary>
    private static string Quote(string argument)
    {
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { backslashes++; continue; }
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
