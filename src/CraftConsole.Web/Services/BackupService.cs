using System.IO.Compression;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Config;
using System.Text.RegularExpressions;

namespace CraftConsole.Web.Services;

/// <summary>
/// Manages backup job definitions (persisted to backups.json) and runs them:
/// each run zips the job's source files/folders into a timestamped archive.
/// </summary>
public sealed partial class BackupService
{
    private readonly EventBroker _broker;
    private readonly ILogger<BackupService> _log;
    private readonly JsonFileStore<List<BackupJob>> _store;

    private readonly ServerRegistry? _registry;
    private readonly FolderReservations _folders;
    private readonly UnfinishedRestores _unfinished;

    private readonly RestoreLeftovers _leftovers;
    private readonly CancellationTokenSource _closing = new();

    /// <summary>How long a server that was kept out of a locked world may take to exit.</summary>
    internal TimeSpan KeptOutServerGrace { get; set; } = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private List<BackupJob>? _jobs;
    private readonly HashSet<Guid> _running = [];
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>How long to wait for the server to confirm a world save before zipping anyway.</summary>
    internal TimeSpan SaveTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Time for chunks still being written when a save can't be flushed.</summary>
    internal TimeSpan UnflushedSaveDelay { get; set; } = TimeSpan.FromSeconds(5);

    // The registry is optional so a service with no servers to pause (tests, or
    // jobs with no ServerId) needs no wiring.
    public BackupService(
        EventBroker broker, SettingsHolder settings, ILogger<BackupService> log,
        ServerRegistry? registry = null)
    {
        _broker = broker;
        _log = log;
        _registry = registry;
        _folders = registry?.Folders ?? new FolderReservations();
        _unfinished = registry?.UnfinishedRestores ?? new UnfinishedRestores(settings.AppDataPath);
        _store = new JsonFileStore<List<BackupJob>>(settings.AppDataPath, "backups.json");
        _leftovers = new RestoreLeftovers(settings.AppDataPath, log);
        _leftovers.DeleteOld();
    }

    private async Task<List<BackupJob>> JobsAsync()
    {
        if (_jobs is null)
        {
            var loaded = await _store.LoadAsync() ?? [];
            lock (_lock) _jobs ??= loaded;
        }
        return _jobs;
    }

    public async Task<List<BackupJob>> SnapshotAsync()
    {
        var jobs = await JobsAsync();
        lock (_lock) return [.. jobs];
    }

    public async Task<BackupJob> AddAsync(BackupJob job)
    {
        var jobs = await JobsAsync();
        lock (_lock) jobs.Add(job);
        await SaveAndPublishAsync();
        return job;
    }

    public async Task<bool> UpdateAsync(Guid id, BackupJob updated)
    {
        var jobs = await JobsAsync();
        lock (_lock)
        {
            var job = jobs.FirstOrDefault(j => j.Id == id);
            if (job is null) return false;
            job.Name = updated.Name;
            job.SourcePaths = updated.SourcePaths;
            job.DestinationPath = updated.DestinationPath;
            job.Compression = updated.Compression;
            job.IsEnabled = updated.IsEnabled;
            job.ServerId = updated.ServerId;
            job.KeepLast = updated.KeepLast;
        }
        await SaveAndPublishAsync();
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var jobs = await JobsAsync();
        lock (_lock)
        {
            var job = jobs.FirstOrDefault(j => j.Id == id);
            if (job is null) return false;
            jobs.Remove(job);
        }
        await SaveAndPublishAsync();
        return true;
    }

    public sealed class BackupDisabledException : InvalidOperationException
    {
        public BackupDisabledException(string message) : base(message) { }
    }

    public async Task<bool> RunAsync(Guid id)
    {
        var jobs = await JobsAsync();
        BackupJob? job;
        lock (_lock) job = jobs.FirstOrDefault(j => j.Id == id);
        if (job is null) return false;
        if (!job.IsEnabled)
            throw new BackupDisabledException($"“{job.Name}” is disabled — enable it before running.");

        // Not while one is being restored: it would save a world that is half one thing and half another.
        List<string> sources = [.. job.SourcePaths.Where(p => !string.IsNullOrWhiteSpace(p) && !p.Contains('\0'))];
        using var folders = _folders.Reserve(FolderUse.Backup, sources);
        // Nor after one that broke off, where "keep last" could also push out the good archive.
        sources.ForEach(_unfinished.ThrowIfUnfinished);

        lock (_lock)
        {
            if (!_running.Add(job.Id))
                throw new BackupAlreadyRunningException($"“{job.Name}” is already running.");
        }

        _broker.Publish("backup-run", new { job.Id, job.Name, Phase = "running" });
        try
        {
            var (zipPath, skipped) = await RunPausedAsync(job);
            job.LastRun = DateTimeOffset.UtcNow;
            // An older archive may hold the only copy of a source that has gone missing.
            if (job.SourcePaths.Where(p => !string.IsNullOrWhiteSpace(p)).All(Path.Exists))
                PruneArchives(job);
            await SaveAndPublishAsync();
            _broker.Publish("backup-run",
                new { job.Id, job.Name, Phase = "done", ZipPath = zipPath, Skipped = skipped });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Backup job {Name} failed", job.Name);
            // Unreadable sources are skipped file by file above, so a permission
            // failure that gets this far is the destination folder.
            var message = PathPermissions.IsPermissionDenied(ex)
                ? PathPermissions.Explain(job.DestinationPath, PlatformPaths.DefaultBackupRoot())
                : ex.Message;
            _broker.Publish("backup-run", new { job.Id, job.Name, Phase = "error", Message = message });
        }
        finally
        {
            lock (_lock) _running.Remove(job.Id);
        }
        return true;
    }

    public sealed class BackupAlreadyRunningException : InvalidOperationException
    {
        public BackupAlreadyRunningException(string message) : base(message) { }
    }

    /// <summary>
    /// Zips the job, first pausing world saving when its server is running so
    /// region files aren't copied mid-write. save-on is always sent afterwards.
    /// Works for managed and RCON alike: both send commands, and both route
    /// replies through the supervisor's console pipeline.
    /// </summary>
    private async Task<(string ZipPath, List<string> Skipped)> RunPausedAsync(BackupJob job)
    {
        var supervisor = job.ServerId is { } sid ? _registry?.TryGet(sid) : null;
        if (supervisor is null || supervisor.Status != ServerStatus.Running)
            return await Task.Run(() => ExecuteBackup(job));

        if (!supervisor.Capabilities.CanSendCommands)
        {
            _log.LogWarning(
                "Backup {Name}: the server can't be told to pause saving, so files may be copied mid-write", job.Name);
            return await Task.Run(() => ExecuteBackup(job));
        }

        var paused = false;
        try
        {
            await supervisor.SendCommandAsync("save-off");
            paused = true;

            // Registered before the command is sent so a fast reply can't be missed.
            var saved = supervisor.WaitForConsoleAsync(
                e => e.Message.Contains("Saved the game", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("Saved the world", StringComparison.OrdinalIgnoreCase), // up to 1.12
                SaveTimeout);
            var canFlush = CanFlush(supervisor.MinecraftVersion);
            await supervisor.SendCommandAsync(canFlush ? "save-all flush" : "save-all");
            if (!await saved)
                _log.LogWarning(
                    "Backup {Name}: no save confirmation within {Seconds}s — zipping anyway",
                    job.Name, SaveTimeout.TotalSeconds);
            // Without a flush the server confirms first and writes the last chunks after.
            else if (!canFlush)
                await Task.Delay(UnflushedSaveDelay);

            return await Task.Run(() => ExecuteBackup(job));
        }
        finally
        {
            if (paused)
            {
                try { await supervisor.SendCommandAsync("save-on"); }
                catch (Exception ex) { _log.LogWarning(ex, "Backup {Name}: could not re-enable saving", job.Name); }
            }
        }
    }

    [GeneratedRegex(@"_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.zip(\.partial)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArchiveSuffix();

    /// <summary>
    /// Whether this job wrote the archive. The whole name has to match: "world_*.zip" would
    /// also take in everything belonging to a job called "world_nether".
    /// </summary>
    private static bool IsArchiveOf(BackupJob job, string fileName)
        => ArchiveSuffix().Match(fileName) is { Success: true } suffix
            && string.Equals(fileName[..suffix.Index], job.Name,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>One the user renamed, e.g. "world_before-update.zip": can be restored, never deleted.</summary>
    private static bool IsRenamedArchiveOf(BackupJob job, string fileName)
        => !ArchiveSuffix().IsMatch(fileName) && fileName.StartsWith(job.Name + "_", StringComparison.Ordinal);

    /// <summary>Paper 1.8 and 1.9 never come back from "save-all flush": the server freezes for good.</summary>
    internal static bool CanFlush(string minecraftVersion)
        => !Version.TryParse(minecraftVersion.Split('-', ' ')[0], out var version) || version >= new Version(1, 10);

    /// <summary>Deletes the oldest archives beyond the job's KeepLast.</summary>
    private void PruneArchives(BackupJob job)
    {
        if (job.KeepLast is not > 0) return;

        try
        {
            var stale = new DirectoryInfo(job.DestinationPath)
                .EnumerateFiles("*.zip")
                .Where(f => IsArchiveOf(job, f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(job.KeepLast.Value);

            foreach (var file in stale)
            {
                try
                {
                    file.Delete();
                    _log.LogInformation("Backup {Name}: deleted old archive {File}", job.Name, file.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning(ex, "Backup {Name}: could not delete {File}", job.Name, file.Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Backup {Name}: retention pass failed", job.Name);
        }
    }

    // ── Restore ───────────────────────────────────────────────────────────

    public sealed record ArchiveInfo(string FileName, long SizeBytes, DateTimeOffset CreatedAt);

    /// <summary>Archives previously written by a job, newest first.</summary>
    public async Task<List<ArchiveInfo>?> ListArchivesAsync(Guid jobId)
    {
        var jobs = await JobsAsync();
        BackupJob? job;
        lock (_lock) job = jobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) return null;

        try
        {
            if (!Directory.Exists(job.DestinationPath)) return [];

            return [.. new DirectoryInfo(job.DestinationPath)
                .EnumerateFiles("*.zip")
                .Where(f => IsArchiveOf(job, f.Name) || IsRenamedArchiveOf(job, f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new ArchiveInfo(f.Name, f.Length, f.LastWriteTimeUtc))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not list archives for {Job}", job.Name);
            return [];
        }
    }

    /// <summary>
    /// Extracts an archive into <paramref name="targetDirectory"/>, overwriting
    /// files it contains. Existing files not present in the archive are left alone.
    /// </summary>
    public async Task RestoreAsync(Guid jobId, string archiveFileName, string targetDirectory)
    {
        var jobs = await JobsAsync();
        BackupJob? job;
        lock (_lock) job = jobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) throw new InvalidOperationException("That backup job no longer exists.");

        // The archive name comes from the client; keep it inside the job's folder.
        if (archiveFileName.Contains("..")
            || archiveFileName.Contains('/')
            || archiveFileName.Contains('\\'))
            throw new InvalidOperationException("Invalid archive name.");

        var archivePath = Path.Combine(job.DestinationPath, archiveFileName);
        if (!File.Exists(archivePath))
            throw new InvalidOperationException($"Archive \"{archiveFileName}\" was not found.");

        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new InvalidOperationException("A target directory is required.");

        WorldRestore restore;
        try { restore = new WorldRestore(archivePath, targetDirectory, _leftovers); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Archive \"{archiveFileName}\" can't be read: {ex.Message}", ex);
        }

        using var opened = restore;
        // Reserved first and checked second; a start does the same, so they can't miss each other.
        using var folder = _folders.Reserve(FolderUse.Restore, restore.Written);
        if (RunningServerIn(restore.Written) is { } running)
            throw new InvalidOperationException(
                $"Stop \"{running}\" before restoring here — restoring over a running world would corrupt it.");
        // Let go of before the folder is, or a server waiting for the folder would find its world locked.
        using var working = restore;
        restore.LockWorlds();

        _broker.Publish("backup-restore", new { job.Id, job.Name, Phase = "running", Archive = archiveFileName });
        var begun = false;
        try
        {
            await Task.Run(async () =>
            {
                await restore.UnpackAsync(_closing.Token);

                if (await ServerThatStayedAsync(restore.Written) is { } early)
                    throw new InvalidOperationException($"\"{early}\" was started outside the panel. Stop it and try again.");
                restore.LockWorlds(includeNew: true);

                _unfinished.Begin(job.Name, archiveFileName, restore.Written);
                begun = true;
                restore.MoveIntoPlace();

                if (await ServerThatStayedAsync(restore.Written) is { } late)
                    throw new InvalidOperationException(
                        $"\"{late}\" was started outside the panel while its files were being replaced, which damages the world. Stop it first.");
            });
            _unfinished.Complete(restore.Written);
            _broker.Publish("backup-restore",
                new { job.Id, job.Name, Phase = "done", Archive = archiveFileName, Target = targetDirectory });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Restore of {Archive} failed", archiveFileName);
            var message = PathPermissions.IsPermissionDenied(ex)
                ? PathPermissions.Explain(targetDirectory, PlatformPaths.DefaultServerRoot())
                : ex is OperationCanceledException ? "Restore stopped because the panel is closing."
                : $"Restore failed: {ex.Message}";
            message += begun
                ? " Only part of the backup may be in place, so restore it again before starting the server."
                : " Nothing was replaced.";
            _broker.Publish("backup-restore",
                new { job.Id, job.Name, Phase = "error", Archive = archiveFileName, Message = message });
            throw new InvalidOperationException(message, ex);
        }
    }

    /// <summary>
    /// Stops any restore that is still unpacking. One already moving files into place is left
    /// to finish: that is quick, and stopping it is what would damage the world.
    /// </summary>
    public void CancelRestores() => _closing.Cancel();

    private string? RunningServerIn(IEnumerable<string> folders)
        => _registry is null ? null : folders.Select(_registry.RunningServerUsing).FirstOrDefault(name => name is not null);

    /// <summary>
    /// A server started by hand during the restore. One that finds the world locked is there
    /// for a few seconds and then exits without having touched it, so give it time to go.
    /// </summary>
    private async Task<string?> ServerThatStayedAsync(IReadOnlyList<string> folders)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (RunningServerIn(folders) is { } name)
        {
            if (waited.Elapsed >= KeptOutServerGrace) return name;
            await Task.Delay(TimeSpan.FromMilliseconds(500), _closing.Token);
        }
        return null;
    }

    /// <summary>
    /// Extracts with an explicit containment check on every entry. A crafted
    /// archive can carry entry names like "../../etc/cron.d/x" (zip slip);
    /// ExtractToDirectory guards this in modern .NET, but the check is done
    /// here too because this method writes wherever the operator points it.
    /// </summary>
    internal static void ExtractArchive(string archivePath, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var targetRoot = Path.GetFullPath(targetDirectory);
        if (!targetRoot.EndsWith(Path.DirectorySeparatorChar))
            targetRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            // Directory entries have an empty name and a trailing separator.
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var destination = Path.GetFullPath(Path.Combine(targetRoot, entry.FullName));

            if (!destination.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Archive entry \"{entry.FullName}\" would be written outside the target directory.");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static (string ZipPath, List<string> Skipped) ExecuteBackup(BackupJob job)
    {
        Directory.CreateDirectory(job.DestinationPath);
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        var zipPath = Path.Combine(job.DestinationPath, $"{job.Name}_{timestamp}.zip");

        // Written under a .partial name and renamed on success, so a crash or a
        // failed run never leaves a truncated .zip that looks like a good archive.
        var partialPath = zipPath + ".partial";
        var skipped = new List<string>();
        try
        {
            using (var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create))
            {
                foreach (var (source, entryRoot) in NameSources(job.SourcePaths))
                {
                    if (File.Exists(source))
                        AddFile(archive, source, entryRoot, job.Compression, skipped);
                    else if (Directory.Exists(source))
                        AddDirectory(archive, source, entryRoot, job.DestinationPath, job.Compression, skipped);
                    else
                        skipped.Add(source);
                }
            }

            // Reported as a failure: an empty archive counted as a success and, with KeepLast,
            // pushed out the last good one.
            using (var written = ZipFile.OpenRead(partialPath))
                if (written.Entries.Count == 0)
                    throw new InvalidOperationException(skipped.Count > 0
                        ? $"Nothing was backed up. Not found or not readable: {string.Join(", ", skipped.Take(3))}"
                        : "Nothing was backed up: the source folders are empty.");

            File.Move(partialPath, zipPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(partialPath); } catch { /* best-effort cleanup */ }
            throw;
        }
        return (zipPath, skipped);
    }

    /// <summary>
    /// The name each source gets inside the archive: its own, or with its parent folder in
    /// front ("survival/world") where two sources share one and would overwrite each other
    /// when restored.
    /// </summary>
    internal static List<(string Source, string EntryRoot)> NameSources(IEnumerable<string> sources)
    {
        var all = sources.Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().TrimEnd('/', '\\'))
            .Distinct().ToList();
        var shared = all.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(string, string)> named = [];
        foreach (var source in all)
        {
            var name = Path.GetFileName(source);
            if (shared.Contains(source) && Path.GetFileName(Path.GetDirectoryName(source)) is { Length: > 0 } parent)
                name = $"{parent}/{name}";

            var unique = name;
            for (var n = 2; !used.Add(unique); n++) unique = $"{name} ({n})";
            named.Add((source, unique));
        }
        return named;
    }

    private static void AddDirectory(
        ZipArchive archive, string directory, string entryRoot, string destination, CompressionLevel compression,
        List<string> skipped)
    {
        var destinationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            // Backing up a folder that holds the backups would put every earlier archive, and
            // the one being written, inside the new one.
            if (ArchiveSuffix().IsMatch(file)
                && string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), destinationRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;

            var relative = Path.GetRelativePath(directory, file);
            var entryName = Path.Combine(entryRoot, relative).Replace('\\', '/');
            AddFile(archive, file, entryName, compression, skipped);
        }
    }

    /// <summary>
    /// Adds one file, or records it as skipped. session.lock is held open by a live
    /// server and is useless in a restore; any other file the OS won't let us read
    /// (Windows locks files a running server has open) is skipped rather than
    /// failing the whole backup.
    /// </summary>
    private static void AddFile(
        ZipArchive archive, string path, string entryName, CompressionLevel compression,
        List<string> skipped)
    {
        if (Path.GetFileName(path).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            archive.CreateEntryFromFile(path, entryName, compression);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(entryName);
        }
    }

    private async Task SaveAndPublishAsync()
    {
        _broker.Publish("backups", new { Jobs = await SnapshotAsync() });

        // The snapshot is taken inside the gate, so an older list can't be written last.
        await _saveGate.WaitAsync();
        try { await _store.SaveAsync(await SnapshotAsync()); }
        finally { _saveGate.Release(); }
    }
}
