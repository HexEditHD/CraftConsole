using System.IO.Compression;
using CraftConsole.Core.Models;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>A server must never start in, or a backup copy, a folder that is being restored into.</summary>
[Collection(nameof(FakeServerCollection))]
public class StartDuringRestoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-during-restore-" + Guid.NewGuid());
    private readonly ServerRegistry _registry;
    private readonly BackupService _backups;
    private readonly ServerProfile _profile;
    private readonly ServerSupervisor _server;
    private string World => Path.Combine(_profile.WorkingDirectory, "world");

    public StartDuringRestoreTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");
        var settings = new SettingsHolder(Path.Combine(_root, "data"));
        var secrets = new RconSecretStore(
            settings, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        var broker = new EventBroker();
        _registry = new ServerRegistry(broker, settings, new HttpClient(), NullLoggerFactory.Instance, secrets);
        _backups = new BackupService(broker, settings, NullLogger<BackupService>.Instance, _registry);

        _profile = FakeServer.Profile(Path.Combine(_root, "server"));
        Directory.CreateDirectory(World);
        _server = _registry.GetOrCreate(_profile.Id);
        _server.RestartBackoff = [TimeSpan.FromMilliseconds(100)];
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _registry.DisposeAllAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 600 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), $"Status {_server.Status}");
    }

    private IDisposable Restoring() => _registry.Folders.Reserve(FolderUse.Restore, _profile.WorkingDirectory);
    private bool SaidItIsWaiting => _server.ConsoleSnapshot().Any(e => e.Message.Contains("starting once it has finished"));

    private async Task<(BackupJob Job, string Archive)> BackUpAsync()
    {
        // Big enough that restoring it can't be over before the next line of the test runs.
        await using (var file = File.Create(Path.Combine(World, "r.0.0.mca"))) file.SetLength(150_000_000);
        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "b", SourcePaths = [World], DestinationPath = Path.Combine(_root, "bk"),
            Compression = CompressionLevel.Fastest,
        });
        await _backups.RunAsync(job.Id);
        return (job, Assert.Single((await _backups.ListArchivesAsync(job.Id))!).FileName);
    }

    [Fact]
    public async Task A_real_restore_keeps_starts_backups_and_other_restores_out_until_it_is_done()
    {
        var (job, archive) = await BackUpAsync();

        var restore = _backups.RestoreAsync(job.Id, archive, _profile.WorkingDirectory);

        var start = await Assert.ThrowsAsync<FolderBusyException>(() => _server.StartAsync(_profile));
        await Assert.ThrowsAsync<FolderBusyException>(() => _backups.RunAsync(job.Id));
        await Assert.ThrowsAsync<FolderBusyException>(() => _backups.RestoreAsync(job.Id, archive, World));
        Assert.False(restore.IsCompleted, "The restore finished too soon to prove anything.");
        Assert.Contains("being restored", start.Message);

        await restore;
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
    }

    [Fact]
    public async Task A_restore_that_fails_gives_the_folder_back()
    {
        var (job, archive) = await BackUpAsync();
        await File.WriteAllTextAsync(Path.Combine(_root, "bk", archive), "not a zip");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _backups.RestoreAsync(job.Id, archive, _profile.WorkingDirectory));

        Assert.False(_registry.Folders.IsBeingRestored(World));
    }

    [Fact]
    public async Task A_restore_is_refused_while_the_server_is_starting_or_running()
    {
        var (job, archive) = await BackUpAsync();
        using (_registry.Folders.Reserve(FolderUse.Start, _profile.WorkingDirectory))
            Assert.Contains("is starting", (await Assert.ThrowsAsync<FolderBusyException>(
                () => _backups.RestoreAsync(job.Id, archive, World))).Message);
        await _server.StartAsync(_profile);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _backups.RestoreAsync(job.Id, archive, World));

        Assert.Contains("Stop \"Fake\"", ex.Message);
    }

    [Fact]
    public async Task An_auto_restart_waits_for_the_restore_then_starts_the_server()
    {
        _profile.AutoRestartOnCrash = true;
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        await _server.SendCommandAsync("crash");
        await UntilAsync(() => _server.Status == ServerStatus.Crashed);

        using (Restoring())
        {
            await UntilAsync(() => SaidItIsWaiting);
            await Task.Delay(300);
            Assert.Equal(ServerStatus.Crashed, _server.Status);
        }

        await UntilAsync(() => _server.Status == ServerStatus.Running);
    }

    [Fact]
    public async Task A_restart_waits_for_the_restore_then_starts_the_server()
    {
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        var restart = _server.RestartAsync();
        await UntilAsync(() => _server.Status == ServerStatus.Stopped);

        using (Restoring())
        {
            await UntilAsync(() => SaidItIsWaiting);
            Assert.False(restart.IsCompleted);
        }

        await restart;
        await UntilAsync(() => _server.Status == ServerStatus.Running);
    }

    [Fact]
    public async Task A_stop_calls_off_a_restart_that_is_waiting()
    {
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        var restart = _server.RestartAsync();
        await UntilAsync(() => _server.Status == ServerStatus.Stopped);

        using (Restoring())
        {
            await UntilAsync(() => SaidItIsWaiting);
            await _server.StopAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => restart);
        }

        Assert.Equal(ServerStatus.Stopped, _server.Status);
        Assert.Null(_server.ProcessId);
    }

    // ── Restores that broke off ───────────────────────────────────────────

    /// <summary>A target the last file can't be written to: a folder is in its place.</summary>
    private async Task<(BackupJob Job, string Archive)> BreakOffARestoreAsync()
    {
        for (var i = 0; i < 3; i++) await File.WriteAllTextAsync(Path.Combine(World, $"r.{i}.0.mca"), "backup");
        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "b", SourcePaths = [World], DestinationPath = Path.Combine(_root, "bk"),
        });
        await _backups.RunAsync(job.Id);
        var archive = Assert.Single((await _backups.ListArchivesAsync(job.Id))!).FileName;

        string last;
        using (var zip = ZipFile.OpenRead(Path.Combine(_root, "bk", archive))) last = zip.Entries[^1].Name;
        File.Delete(Path.Combine(World, last));
        Directory.CreateDirectory(Path.Combine(World, last));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _backups.RestoreAsync(job.Id, archive, _profile.WorkingDirectory));
        Assert.Contains("Only part of the backup may be in place", ex.Message);
        Directory.Delete(Path.Combine(World, last));
        return (job, archive);
    }

    [Fact]
    public async Task After_a_restore_breaks_off_the_server_and_backups_wait_for_a_complete_one()
    {
        var (job, archive) = await BreakOffARestoreAsync();

        var ex = await Assert.ThrowsAsync<UnfinishedRestoreException>(() => _server.StartAsync(_profile));
        Assert.Contains("didn't finish", ex.Message);
        await Assert.ThrowsAsync<UnfinishedRestoreException>(() => _backups.RunAsync(job.Id));

        // Still known after the panel has been closed and opened again.
        Assert.NotNull(new UnfinishedRestores(Path.Combine(_root, "data")).Find(_profile.WorkingDirectory));

        await _backups.RestoreAsync(job.Id, archive, _profile.WorkingDirectory);
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        Assert.Null(new UnfinishedRestores(Path.Combine(_root, "data")).Find(_profile.WorkingDirectory));
    }

    [Fact]
    public async Task The_user_can_start_on_an_unfinished_restore_anyway()
    {
        await BreakOffARestoreAsync();

        await _server.StartAsync(_profile, acceptUnfinishedRestore: true);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        await _server.StopAsync();

        await _server.StartAsync(_profile); // not asked again
    }

    [Fact]
    public async Task An_auto_restart_does_not_start_on_an_unfinished_restore()
    {
        _profile.AutoRestartOnCrash = true;
        await _server.StartAsync(_profile);
        await UntilAsync(() => _server.Status == ServerStatus.Running);
        _registry.UnfinishedRestores.Begin("b", "b.zip", [World]);

        await _server.SendCommandAsync("crash");

        await UntilAsync(() => _server.ConsoleSnapshot().Any(e => e.Message.Contains("Auto-restart failed")));
        Assert.Equal(ServerStatus.Crashed, _server.Status);
    }

    [Fact]
    public async Task Restoring_a_whole_server_folder_leaves_the_servers_beside_it_alone()
    {
        await File.WriteAllTextAsync(Path.Combine(World, "level.dat"), "A");
        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "whole", SourcePaths = [_profile.WorkingDirectory], DestinationPath = Path.Combine(_root, "bk"),
        });
        await _backups.RunAsync(job.Id);
        var archive = Assert.Single((await _backups.ListArchivesAsync(job.Id))!).FileName;
        var neighbour = FakeServer.Profile(Path.Combine(_root, "neighbour"));
        Directory.CreateDirectory(neighbour.WorkingDirectory);
        var running = _registry.GetOrCreate(neighbour.Id);
        await running.StartAsync(neighbour);
        await UntilAsync(() => running.Status == ServerStatus.Running);

        // The archive holds "server/…", so it goes back into the folder around it.
        await _backups.RestoreAsync(job.Id, archive, _root);

        Assert.Equal(ServerStatus.Running, running.Status);
        await _server.StartAsync(_profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _backups.RestoreAsync(job.Id, archive, _root));
    }

    [Fact]
    public void Only_a_restore_needs_the_folder_to_itself()
    {
        var folders = new FolderReservations();
        using var start = folders.Reserve(FolderUse.Start, _profile.WorkingDirectory);
        using var backup = folders.Reserve(FolderUse.Backup, World);

        Assert.Throws<FolderBusyException>(() => folders.Reserve(FolderUse.Restore, World));
        using var elsewhere = folders.Reserve(FolderUse.Restore, Path.Combine(_root, "server2"));
    }
}
