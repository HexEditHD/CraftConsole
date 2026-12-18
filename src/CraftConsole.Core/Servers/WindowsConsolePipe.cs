using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CraftConsole.Core.Servers;

/// <summary>
/// The Windows half of <see cref="ConsolePipe"/>. The server is given its own handle to the
/// writing end of its input, which it never uses but which keeps the pipe open. A later panel
/// finds that handle in the server's handle table and copies it back.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsConsolePipe
{
    // SYNCHRONIZE | FILE_WRITE_DATA. All that writing needs, and how the handle is recognised
    // later: pipes opened the usual ways carry more rights than these. Other kinds of handle
    // do have this value, so the type is checked as well.
    private const uint InputAccess = 0x00100002;

    private const uint DuplicateRight = 0x0040, QueryInformation = 0x0400, SameAccess = 2, PipeType = 3;
    private const int HandleInformation = 51, LengthMismatch = unchecked((int)0xC0000004);

    /// <summary>Best effort: without it the server still runs, but later panels can't send it commands.</summary>
    public static void LeaveOpen(System.Diagnostics.Process process)
    {
        SafeHandle? input = process.StandardInput.BaseStream switch
        {
            FileStream file => file.SafeFileHandle,
            PipeStream pipe => pipe.SafePipeHandle,
            _ => null,
        };
        if (input is null) return;

        // Not inheritable, so programs the server starts don't hold its input open too.
        DuplicateHandle(GetCurrentProcess(), input, process.SafeHandle, out _, InputAccess, inherit: false, 0);
    }

    public static FileStream? TryOpen(int pid)
    {
        using var process = OpenProcess(DuplicateRight | QueryInformation, false, pid);
        if (process.IsInvalid) return null;

        SafeFileHandle? input = null;
        foreach (var value in FindCandidates(process))
        {
            if (!DuplicateHandle(process, value, GetCurrentProcess(), out var copy, 0, inherit: false, SameAccess)
                || GetFileType(copy) != PipeType)
            {
                copy.Dispose();
                continue;
            }

            if (input is not null)
            {
                // Can't tell which is the input, and the wrong one would send commands elsewhere.
                copy.Dispose();
                input.Dispose();
                return null;
            }
            input = copy;
        }
        return input is null ? null : new FileStream(input, FileAccess.Write, bufferSize: 0);
    }

    private static List<nint> FindCandidates(SafeProcessHandle process)
    {
        var buffer = new byte[64 * 1024];
        int status;
        while ((status = NtQueryInformationProcess(process, HandleInformation, buffer, buffer.Length, out var needed))
               == LengthMismatch)
        {
            // Room to spare, as a busy server may open more before the next try.
            buffer = new byte[Math.Max(needed, buffer.Length) * 2];
        }
        if (status != 0) return [];

        var count = (int)MemoryMarshal.Read<nint>(buffer);
        var found = new List<nint>();
        foreach (var entry in MemoryMarshal.Cast<byte, HandleEntry>(buffer.AsSpan(2 * nint.Size))[..count])
            if (entry.GrantedAccess == InputAccess) found.Add(entry.Value);
        return found;
    }

    /// <summary>PROCESS_HANDLE_TABLE_ENTRY_INFO.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct HandleEntry(
        nint Value, nint HandleCount, nint PointerCount,
        uint GrantedAccess, uint TypeIndex, uint Attributes, uint Reserved);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        nint sourceProcess, SafeHandle source, SafeProcessHandle targetProcess, out nint target,
        uint access, bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        SafeProcessHandle sourceProcess, nint source, nint targetProcess, out SafeFileHandle target,
        uint access, bool inherit, uint options);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeProcessHandle process, int infoClass, [Out] byte[] info, int size, out int needed);
}
