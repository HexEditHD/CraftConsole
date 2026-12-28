namespace CraftConsole.Web.Services;

/// <summary>
/// Holds the session.lock of worlds the way a server does. From Minecraft 1.16 on a server
/// locks that file and refuses to open a world where something else has. Older ones only
/// write to it, so for them this neither shows a running server nor keeps one out.
///
/// On Linux a process loses such a lock when it closes the file by any handle, so nothing
/// else in the panel may open one while it is held here.
/// </summary>
internal sealed class WorldLocks : IDisposable
{
    public const string FileName = "session.lock";

    private readonly Dictionary<string, FileStream> _held = [];

    /// <exception cref="InvalidOperationException">A server is using the world.</exception>
    public void Take(string world)
    {
        if (_held.ContainsKey(world) || OperatingSystem.IsMacOS()) return; // .NET can't lock there

        FileStream? file = null;
        try
        {
            Directory.CreateDirectory(world);
            file = new FileStream(Path.Combine(world, FileName),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            file.Lock(0, long.MaxValue); // the range Java's tryLock() uses
            _held[world] = file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            file?.Dispose();
            // Anything else, such as a network disk without locks, says nothing about a server.
            // The check for running processes still applies.
            if (!IsHeldElsewhere(ex)) return;
            throw new InvalidOperationException(
                $"A Minecraft server is using the world in \"{world}\". Stop it before restoring here.", ex);
        }
    }

    // EAGAIN on Linux; a sharing or lock violation on Windows.
    private static bool IsHeldElsewhere(Exception ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 32 or 33
        : ex is IOException && ex.HResult == 11;

    public void Dispose()
    {
        foreach (var file in _held.Values) file.Dispose();
        _held.Clear();
    }
}
