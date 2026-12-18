using System.IO.Compression;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Config;

namespace CraftConsole.Web.Services;

/// <summary>
/// Manages backup job definitions (persisted to backups.json) and runs them:
/// each run zips the job's source files/folders into a timestamped archive.
/// </summary>
public sealed class BackupService
{
    private readonly EventBroker _broker;
    private readonly ILogger<BackupService> _log;
    private readonly JsonFileStore<List<BackupJob>> _store;

    private readonly ServerRegistry? _registry;

    private readonly object _lock = new();
    private List<BackupJob>? _jobs;
    private readonly HashSet<Guid> _running = [];

    /// <summary>How long to wait for the server to confirm a world save before zipping anyway.</summary>
    internal TimeSpan SaveTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // The registry is optional so a service with no servers to pause (tests, or
    // jobs with no ServerId) needs no wiring.
    public BackupService(
        EventBroker broker, SettingsHolder settings, ILogger<BackupService> log,
        ServerRegistry? registry = null)
    {
        _broker = broker;
        _log = log;
        _registry = registry;
        _store = new JsonFileStore<List<BackupJob>>(settings.AppDataPath, "backups.json");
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
                e => e.Message.Contains("Saved the game", StringComparison.OrdinalIgnoreCase), SaveTimeout);
            await supervisor.SendCommandAsync("save-all flush");
            if (!await saved)
                _log.LogWarning(
                    "Backup {Name}: no save confirmation within {Seconds}s — zipping anyway",
                    job.Name, SaveTimeout.TotalSeconds);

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

    /// <summary>Deletes the oldest archives beyond the job's KeepLast.</summary>
    private void PruneArchives(BackupJob job)
    {
        if (job.KeepLast is not > 0) return;

        try
        {
            var stale = new DirectoryInfo(job.DestinationPath)
                .EnumerateFiles($"{job.Name}_*.zip")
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
                .EnumerateFiles($"{job.Name}_*.zip")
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

        _broker.Publish("backup-restore", new { job.Id, job.Name, Phase = "running", Archive = archiveFileName });
        try
        {
            await Task.Run(() => ExtractArchive(archivePath, targetDirectory));
            _broker.Publish("backup-restore",
                new { job.Id, job.Name, Phase = "done", Archive = archiveFileName, Target = targetDirectory });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Restore of {Archive} failed", archiveFileName);
            var message = PathPermissions.IsPermissionDenied(ex)
                ? PathPermissions.Explain(targetDirectory, PlatformPaths.DefaultServerRoot())
                : $"Restore failed: {ex.Message}";
            _broker.Publish("backup-restore",
                new { job.Id, job.Name, Phase = "error", Archive = archiveFileName, Message = message });
            throw new InvalidOperationException(message, ex);
        }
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
                foreach (var source in job.SourcePaths)
                {
                    if (File.Exists(source))
                        AddFile(archive, source, Path.GetFileName(source), job.Compression, skipped);
                    else if (Directory.Exists(source))
                        AddDirectory(archive, source, Path.GetFileName(source.TrimEnd('/', '\\')),
                            job.Compression, skipped);
                }
            }
            File.Move(partialPath, zipPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(partialPath); } catch { /* best-effort cleanup */ }
            throw;
        }
        return (zipPath, skipped);
    }

    private static void AddDirectory(
        ZipArchive archive, string directory, string entryRoot, CompressionLevel compression,
        List<string> skipped)
    {
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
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
        await _store.SaveAsync(await SnapshotAsync());
    }
}
