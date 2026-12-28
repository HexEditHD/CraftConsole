using System.IO.Compression;

namespace CraftConsole.Web.Services;

/// <summary>
/// One restore: unpacks an archive beside what it replaces, then moves the files into place.
/// Only that last step touches the world, and on one disk it is a matter of renames, so
/// whatever goes wrong while unpacking leaves the world as it was.
/// </summary>
internal sealed class WorldRestore : IDisposable
{
    private sealed record Item(ZipArchiveEntry Entry, string Destination, string Staged);

    private readonly ZipArchive _archive;
    private readonly RestoreLeftovers _leftovers;
    private readonly string _target;
    private readonly List<Item> _items = [];
    private readonly HashSet<string> _stages = [];
    private readonly WorldLocks _locks = new();

    /// <summary>
    /// What the archive writes to: "world" in the target rather than the target itself, which
    /// can be a folder that holds other servers too.
    /// </summary>
    public List<string> Written { get; }

    /// <exception cref="InvalidOperationException">An entry would land outside the target.</exception>
    public WorldRestore(string archivePath, string targetDirectory, RestoreLeftovers leftovers)
    {
        _leftovers = leftovers;
        _target = Path.GetFullPath(targetDirectory);
        var root = Path.EndsInDirectorySeparator(_target) ? _target : _target + Path.DirectorySeparatorChar;
        var stageName = RestoreLeftovers.Prefix + Guid.NewGuid().ToString("N");

        _archive = ZipFile.OpenRead(archivePath);
        try
        {
            HashSet<string> written = [];
            foreach (var entry in _archive.Entries)
            {
                // Directory entries have no name. A session.lock is worthless in a backup, and
                // replacing the one held below would let go of it.
                if (entry.Name.Length == 0 || entry.Name.Equals(WorldLocks.FileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // A crafted archive can carry names like "../../etc/cron.d/x" (zip slip), and
                // this writes wherever the operator points it.
                var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Archive entry \"{entry.FullName}\" would be written outside the target directory.");

                var top = Path.Combine(root, Path.GetRelativePath(root, destination).Split(Path.DirectorySeparatorChar)[0]);
                written.Add(top);

                // Inside the folder being replaced where there is one: it can be a link to
                // another disk, and the panel may not be allowed to write beside it.
                var stage = Path.Combine(Directory.Exists(top) ? top : _target, stageName);
                _stages.Add(stage);
                _items.Add(new Item(entry, destination, Path.Combine(stage, _items.Count.ToString())));
            }
            Written = written.Count > 0 ? [.. written] : [_target];
        }
        catch
        {
            _archive.Dispose();
            throw;
        }
    }

    /// <summary>Keeps servers from Minecraft 1.16 on out of the worlds until this is disposed.</summary>
    /// <exception cref="InvalidOperationException">A server is using one of them.</exception>
    public void LockWorlds(bool includeNew = false)
    {
        HashSet<string> folders = [];
        foreach (var item in _items)
        {
            var folder = Path.GetDirectoryName(item.Destination)!;
            // level.dat makes it a world even if no server has run there yet.
            if (Path.GetFileName(item.Destination) == "level.dat" && (includeNew || Directory.Exists(folder)))
                _locks.Take(folder);
            for (var f = folder; f is not null && folders.Add(f); f = Path.GetDirectoryName(f))
                if (File.Exists(Path.Combine(f, WorldLocks.FileName))) _locks.Take(f);
        }
    }

    public async Task UnpackAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_target);
        _leftovers.Add(_stages);
        foreach (var stage in _stages)
        {
            Directory.CreateDirectory(stage);
            var needed = _items.Where(i => Path.GetDirectoryName(i.Staged) == stage).Sum(i => i.Entry.Length);
            if (FreeSpace(stage) is { } free && free < needed)
                throw new InvalidOperationException(
                    $"There isn't enough disk space. Unpacking the backup needs {Megabytes(needed)} and {Megabytes(free)} is free.");
        }

        foreach (var item in _items) await item.Entry.ExtractToFileAsync(item.Staged, overwrite: true, ct);
    }

    /// <summary>Moves everything into place. Files that aren't in the archive are left alone.</summary>
    public void MoveIntoPlace()
    {
        foreach (var item in _items)
        {
            var destination = item.Destination;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
            {
                // A move replaces the file itself, so keep what writing into it used to keep.
                destination = File.ResolveLinkTarget(destination, returnFinalTarget: true)?.FullName ?? destination;
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(item.Staged, File.GetUnixFileMode(destination));
            }
            File.Move(item.Staged, destination, overwrite: true);
        }
    }

    public void Dispose()
    {
        _archive.Dispose();
        _leftovers.Delete(_stages);
        _locks.Dispose();
    }

    private static string Megabytes(long bytes) => $"{bytes / 1_000_000:N0} MB";

    private static long? FreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // a network share, for one; running out is safe anyway, just slower to find out
        }
    }
}
