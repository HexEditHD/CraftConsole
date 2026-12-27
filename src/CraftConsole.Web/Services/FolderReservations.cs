using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

public enum FolderUse { Start, Backup, Restore }

/// <summary>The folder is in use for something that can't overlap with what was asked.</summary>
public sealed class FolderBusyException(string message) : InvalidOperationException(message);

/// <summary>
/// Keeps a restore apart from anything else that touches the same files. A server that starts
/// halfway through one reads a mix of old and new region files, and loses chunks for good.
///
/// Whoever wants a folder reserves it first and checks its state after, so of two that
/// arrive together one always sees the other. Starts and backups may share a folder; a
/// restore needs it, and any folder inside or around it, to itself.
/// </summary>
public sealed class FolderReservations
{
    private readonly object _lock = new();
    private readonly List<Reservation> _held = [];

    /// <exception cref="FolderBusyException">Something else has the folder.</exception>
    public IDisposable Reserve(FolderUse use, params IReadOnlyList<string> folders)
    {
        lock (_lock)
        {
            var conflict = _held.FirstOrDefault(held =>
                (use == FolderUse.Restore || held.Use == FolderUse.Restore) && held.Overlaps(folders));
            if (conflict is not null) throw new FolderBusyException(Explain(use, conflict.Use));

            var reservation = new Reservation(this, use, folders);
            _held.Add(reservation);
            return reservation;
        }
    }

    /// <summary>Completes once nothing is being restored into the folder; at once if nothing is.</summary>
    public async Task WaitForRestoreAsync(string folder, CancellationToken ct)
    {
        while (RestoreInto(folder) is { } restore) await restore.Released.WaitAsync(ct);
    }

    public bool IsBeingRestored(string folder) => RestoreInto(folder) is not null;

    private Reservation? RestoreInto(string folder)
    {
        lock (_lock) return _held.FirstOrDefault(h => h.Use == FolderUse.Restore && h.Overlaps([folder]));
    }

    private static string Explain(FolderUse wanted, FolderUse holder) => (wanted, holder) switch
    {
        (FolderUse.Start, _) =>
            "A backup is being restored into this folder. Start the server once it has finished.",
        (FolderUse.Restore, FolderUse.Start) =>
            "The server in this folder is starting. Stop it before restoring here.",
        (FolderUse.Restore, FolderUse.Backup) =>
            "This folder is being backed up. Try again once the backup has finished.",
        _ => "A backup is being restored into this folder. Try again once it has finished.",
    };

    private sealed class Reservation(FolderReservations owner, FolderUse use, IReadOnlyList<string> folders) : IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FolderUse Use => use;
        public Task Released => _released.Task;

        public bool Overlaps(IReadOnlyList<string> others)
            => folders.Any(mine => others.Any(other => RunningServerDetector.Overlap(mine, other)));

        public void Dispose()
        {
            lock (owner._lock) owner._held.Remove(this);
            _released.TrySetResult();
        }
    }
}
