using System.Text;

namespace CraftConsole.Core.Servers;

/// <summary>
/// Follows the log of a server whose output the panel doesn't receive.
///
/// logs/latest.log is not necessarily that server's log: a second server started in
/// the same folder — even one that fails at once on the world lock — rotates the file
/// away while the first keeps writing to the old, possibly deleted, one. So on Linux
/// this reads whichever log the process itself has open, and only falls back to
/// latest.log where that can't be determined.
/// </summary>
internal sealed class ServerLogTail(JavaProcess process, string workingDirectory) : IDisposable
{
    // Enough for a day's log on any normal server without reading a runaway one whole.
    internal const long MaxInitialBytes = 16 * 1024 * 1024;

    private readonly string _logs = Path.Combine(workingDirectory, "logs");
    private readonly List<byte> _partial = [];
    private FileStream? _open;        // the process's own log (Linux)
    private long _fallbackPosition;
    private bool _first = true;

    /// <summary>True once any log has been read.</summary>
    public bool HasSource { get; private set; }

    /// <summary>True when the beginning of an oversized log was skipped.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Complete lines written since the last call.</summary>
    public List<string> ReadNew()
    {
        var lines = new List<string>();
        try
        {
            var source = FindProcessLog();
            if (source is { } found && (_open is null || found.Target != OwnTarget(_open)))
            {
                // Rotated: finish the old file before moving to the new one.
                if (_open is not null) Drain(_open, lines);
                _open?.Dispose();
                _open = Open(found.Path);
            }

            if (_open is not null) Drain(_open, lines);
            else ReadFallback(lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mid-rotation, or gone with the process; the next call tries again.
        }
        return lines;
    }

    private void ReadFallback(List<string> lines)
    {
        var latest = new FileInfo(Path.Combine(_logs, "latest.log"));
        // Last touched before this server started: left over from an earlier run.
        if (!latest.Exists || latest.LastWriteTimeUtc < process.StartedAt.UtcDateTime.AddSeconds(-5)) return;

        // Reopened every time: a held handle would keep following a rotated file.
        using var stream = Open(latest.FullName);
        if (stream.Length < _fallbackPosition)
        {
            _fallbackPosition = 0;
            _partial.Clear();
        }
        stream.Position = _fallbackPosition;
        Drain(stream, lines);
        _fallbackPosition = stream.Position;
    }

    private void Drain(FileStream stream, List<string> lines)
    {
        HasSource = true;
        var skipPartialLine = false;
        if (_first && stream.Length > MaxInitialBytes)
        {
            stream.Position = stream.Length - MaxInitialBytes;
            Truncated = skipPartialLine = true;
        }
        _first = false;

        var buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            var chunk = buffer.AsSpan(0, read);
            int newline;
            while ((newline = chunk.IndexOf((byte)'\n')) >= 0)
            {
                _partial.AddRange(chunk[..newline]);
                if (!skipPartialLine) lines.Add(Encoding.UTF8.GetString([.. _partial]).TrimEnd('\r'));
                skipPartialLine = false;
                _partial.Clear();
                chunk = chunk[(newline + 1)..];
            }
            _partial.AddRange(chunk);
        }
    }

    private (string Path, string Target)? FindProcessLog()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{process.Pid}/fd"))
            {
                if (JavaProcessInspector.ReadLink(fd) is not { } target
                    || !target.StartsWith(_logs + "/", StringComparison.Ordinal)) continue;

                var name = Path.GetFileName(target.Replace(" (deleted)", ""));
                // Forge keeps a debug.log open beside the one a console would show.
                if (name.EndsWith(".log", StringComparison.Ordinal)
                    && !name.StartsWith("debug", StringComparison.Ordinal))
                    return (fd, target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // Our handle and the server's point at the same file exactly when the kernel gives
    // them the same name — including after a rename or delete, which changes both.
    private static string? OwnTarget(FileStream stream)
        => JavaProcessInspector.ReadLink($"/proc/self/fd/{stream.SafeFileHandle.DangerousGetHandle()}");

    private static FileStream Open(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public void Dispose() => _open?.Dispose();
}
