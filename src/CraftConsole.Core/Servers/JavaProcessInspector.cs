using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace CraftConsole.Core.Servers;

/// <summary>One running java process, as the operating system describes it.</summary>
/// <param name="Identity">
/// Distinguishes this process from a later one that was handed the same pid.
/// </param>
/// <param name="WorkingDirectory">Null when the panel isn't allowed to read it (another user's process).</param>
public sealed record JavaProcess(
    int Pid,
    long Identity,
    DateTimeOffset StartedAt,
    string JavaPath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory)
{
    /// <summary>argv[0] — may be a bare "java" or a symlink, where JavaPath is the real binary.</summary>
    public string LaunchedAs { get; init; } = JavaPath;
}

/// <summary>
/// Reads command lines and working directories of processes the panel did not
/// start. .NET exposes neither for a foreign process, hence /proc on Linux and
/// the process's own environment block on Windows. Anywhere else finds nothing.
/// </summary>
public static class JavaProcessInspector
{
    public static List<JavaProcess> FindAll()
    {
        var found = new List<JavaProcess>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (Inspect(process.Id) is { } info && IsJava(info)) found.Add(info);
                }
                catch { /* exited meanwhile, or not ours to look at */ }
            }
        }
        return found;
    }

    /// <summary>Null when the process is gone or its command line can't be read.</summary>
    public static JavaProcess? Inspect(int pid)
    {
        if (GetIdentity(pid) is not { } identity) return null;

        List<string> commandLine;
        string? executable, workingDirectory;
        if (OperatingSystem.IsLinux())
        {
            commandLine = [.. File.ReadAllText($"/proc/{pid}/cmdline").TrimEnd('\0').Split('\0')];
            executable = ReadLink($"/proc/{pid}/exe");
            workingDirectory = ReadLink($"/proc/{pid}/cwd");
        }
        else if (OperatingSystem.IsWindows())
        {
            (commandLine, workingDirectory) = ReadWindowsParameters(pid);
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            try { executable = process.MainModule?.FileName; }
            catch { executable = null; }
        }
        else return null;

        if (commandLine is [] or [""]) return null;

        return new JavaProcess(
            pid, identity, ReadStartTime(pid), executable ?? commandLine[0],
            commandLine.GetRange(1, commandLine.Count - 1), workingDirectory)
        { LaunchedAs = commandLine[0] };
    }

    /// <summary>Null once the process has exited.</summary>
    public static long? GetIdentity(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // Start time in clock ticks since boot. Process.StartTime is derived from
                // the wall clock, which jumps when WSL or a VM resumes from sleep.
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                return fields[0] is "Z" or "X" ? null : long.Parse(fields[19]);
            }

            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.Ticks;
        }
        catch { return null; }
    }

    /// <summary>A symlink's target exactly as the kernel reports it; null if unreadable.</summary>
    internal static string? ReadLink(string path)
    {
        try { return new FileInfo(path).LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static DateTimeOffset ReadStartTime(int pid)
    {
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        return new DateTimeOffset(process.StartTime);
    }

    private static bool IsJava(JavaProcess process)
        => IsJavaName(process.LaunchedAs) || IsJavaName(process.JavaPath);

    private static bool IsJavaName(string path)
        => Path.GetFileNameWithoutExtension(path).ToLowerInvariant() is "java" or "javaw";

    // ── Windows ───────────────────────────────────────────────────────────

    private const uint QueryInformation = 0x0400, ReadMemory = 0x0010;

    // Offsets in the 64-bit PEB and RTL_USER_PROCESS_PARAMETERS. Undocumented but
    // unchanged since Vista; every process viewer depends on them.
    private const int PebParameters = 0x20, ParametersDirectory = 0x38, ParametersCommandLine = 0x70;

    [SupportedOSPlatform("windows")]
    private static (List<string> CommandLine, string? WorkingDirectory) ReadWindowsParameters(int pid)
    {
        var handle = OpenProcess(QueryInformation | ReadMemory, false, pid);
        if (handle == 0) return ([], null);
        try
        {
            var basic = new nint[6];
            if (NtQueryInformationProcess(handle, 0, basic, basic.Length * nint.Size, out _) != 0)
                return ([], null);

            var parameters = (nint)BitConverter.ToInt64(ReadBytes(handle, basic[1] + PebParameters, 8));
            var commandLine = ReadUnicodeString(handle, parameters + ParametersCommandLine);
            var directory = ReadUnicodeString(handle, parameters + ParametersDirectory);
            return (SplitCommandLine(commandLine),
                directory.Length == 0 ? null : Path.TrimEndingDirectorySeparator(directory));
        }
        finally { CloseHandle(handle); }
    }

    private static string ReadUnicodeString(nint process, nint address)
    {
        var header = ReadBytes(process, address, 16);
        var length = BitConverter.ToUInt16(header, 0);
        return length == 0
            ? ""
            : Encoding.Unicode.GetString(ReadBytes(process, (nint)BitConverter.ToInt64(header, 8), length));
    }

    private static byte[] ReadBytes(nint process, nint address, int count)
    {
        var buffer = new byte[count];
        if (!ReadProcessMemory(process, address, buffer, count, out var read) || read != count)
            throw new IOException("Could not read the process parameters.");
        return buffer;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> SplitCommandLine(string commandLine)
    {
        if (commandLine.Length == 0) return [];
        var array = CommandLineToArgvW(commandLine, out var count);
        if (array == 0) return [];
        try
        {
            return [.. Enumerable.Range(0, count)
                .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(array, i * nint.Size)) ?? "")];
        }
        finally { LocalFree(array); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, nint size, out nint read);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint process, int infoClass, [Out] nint[] info, int size, out int returned);
}
