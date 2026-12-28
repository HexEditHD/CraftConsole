using System.Diagnostics;
using System.IO.Compression;
using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>A restore replaces nothing until it has unpacked everything, and keeps servers out meanwhile.</summary>
[Collection(nameof(FakeServerCollection))]
public class RestoreStagingTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-staging-" + Guid.NewGuid());
    private readonly SettingsHolder _settings;
    private readonly ServerRegistry _registry;
    private readonly BackupService _backups;
    private readonly List<Process> _started = [];

    /// <summary>What the panel sees when it looks for servers it didn't start.</summary>
    private volatile Func<IEnumerable<JavaProcess>> _processes = () => [];

    private string Server => Path.Combine(_root, "server");
    private string World => Path.Combine(Server, "world");
    private string Level => Path.Combine(World, "level.dat");

    public RestoreStagingTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");
        _settings = new SettingsHolder(Path.Combine(_root, "data"));
        var secrets = new RconSecretStore(
            _settings, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        var broker = new EventBroker();
        _registry = new ServerRegistry(broker, _settings, new HttpClient(), NullLoggerFactory.Instance, secrets,
            new RunningServerDetector(() => _processes()));
        _backups = new BackupService(broker, _settings, NullLogger<BackupService>.Instance, _registry)
        {
            KeptOutServerGrace = TimeSpan.FromSeconds(2),
        };
        Directory.CreateDirectory(World);
        File.WriteAllText(Path.Combine(Server, "eula.txt"), "eula=true"); // how the panel knows a server folder
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var process in _started)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            process.Dispose();
        }
        await _registry.DisposeAllAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Backs up a world reading "backup", then changes it to "current".</summary>
    private async Task<(Guid Job, string Archive)> BackUpAsync(long extraBytes = 0)
    {
        await File.WriteAllTextAsync(Level, "backup");
        if (extraBytes > 0)
            await using (var file = File.Create(Path.Combine(World, "r.0.0.mca"))) file.SetLength(extraBytes);
        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "b", SourcePaths = [World], DestinationPath = Path.Combine(_root, "bk"),
            Compression = CompressionLevel.Fastest,
        });
        await _backups.RunAsync(job.Id);
        await File.WriteAllTextAsync(Level, "current");
        return (job.Id, Assert.Single((await _backups.ListArchivesAsync(job.Id))!).FileName);
    }

    private Process StartByHand()
    {
        var start = new ProcessStartInfo(FakeServer.Path)
        {
            WorkingDirectory = Server, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        start.Environment["CRAFTCONSOLE_FAKE_LOCK"] = "1";
        var process = Process.Start(start)!;
        _started.Add(process);
        return process;
    }

    private static async Task<bool> SaysAsync(Process process, string text)
    {
        while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) is { } line)
            if (line.Contains(text)) return true;
        return false;
    }

    private JavaProcess ServerInFolder() => new(
        1, 1, DateTimeOffset.Now, "java", ["-jar", "server.jar", "nogui"], Server);

    private string[] Leftovers() => Directory.GetDirectories(_root, RestoreLeftovers.Prefix + "*", SearchOption.AllDirectories);

    [Fact]
    public async Task Closing_the_panel_while_unpacking_leaves_the_world_as_it_was()
    {
        var (job, archive) = await BackUpAsync(extraBytes: 3_000_000_000);

        var restore = _backups.RestoreAsync(job, archive, Server);
        for (var i = 0; i < 400 && Leftovers().Length == 0; i++) await Task.Delay(10);
        Assert.NotEmpty(Leftovers());
        var closing = Stopwatch.StartNew();
        _backups.CancelRestores();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => restore);
        Assert.Contains("Nothing was replaced", ex.Message);
        Assert.True(closing.Elapsed < TimeSpan.FromSeconds(10), $"Took {closing.Elapsed}");
        Assert.Equal("current", await File.ReadAllTextAsync(Level));
        Assert.Empty(Leftovers());
        Assert.Null(_registry.UnfinishedRestores.Find(Server));
    }

    [Fact]
    public async Task What_a_killed_panel_left_behind_is_deleted_and_nothing_else()
    {
        var stage = Path.Combine(World, RestoreLeftovers.Prefix + "x");
        Directory.CreateDirectory(stage);
        await File.WriteAllTextAsync(Path.Combine(stage, "0"), "half");
        var leftovers = new RestoreLeftovers(_settings.AppDataPath, NullLogger.Instance);
        leftovers.Add([stage, World]);

        _ = new BackupService(new EventBroker(), _settings, NullLogger<BackupService>.Instance);

        Assert.False(Directory.Exists(stage));
        Assert.True(Directory.Exists(World));
    }

    [Fact]
    public async Task A_server_that_locks_its_world_is_noticed_without_knowing_its_folder()
    {
        var (job, archive) = await BackUpAsync();
        Assert.True(await SaysAsync(StartByHand(), "Done ("));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _backups.RestoreAsync(job, archive, Server));

        Assert.Contains("is using the world", ex.Message);
        Assert.Equal("current", await File.ReadAllTextAsync(Level));
    }

    [Fact]
    public async Task A_server_started_by_hand_during_a_restore_is_kept_out()
    {
        using (var locks = new WorldLocks())
        {
            locks.Take(World);
            var kept = StartByHand();
            Assert.True(await SaysAsync(kept, "already locked"));
            await kept.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.True(await SaysAsync(StartByHand(), "Done ("));
    }

    [Fact]
    public async Task A_server_that_was_kept_out_does_not_fail_the_restore()
    {
        var (job, archive) = await BackUpAsync();
        var looks = 0;
        // Not there for the first look, seen for the next two, then gone.
        _processes = () => Interlocked.Increment(ref looks) is 2 or 3 ? [ServerInFolder()] : [];

        await _backups.RestoreAsync(job, archive, Server);

        Assert.True(looks > 3, $"Looked {looks} times");
        Assert.Equal("backup", await File.ReadAllTextAsync(Level));
        Assert.Null(_registry.UnfinishedRestores.Find(Server));
    }

    [Fact]
    public async Task A_server_that_ignores_the_lock_stops_the_restore_before_anything_is_replaced()
    {
        var (job, archive) = await BackUpAsync();
        var looks = 0;
        _processes = () => Interlocked.Increment(ref looks) > 1 ? [ServerInFolder()] : [];

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _backups.RestoreAsync(job, archive, Server));

        Assert.Contains("Nothing was replaced", ex.Message);
        Assert.Equal("current", await File.ReadAllTextAsync(Level));
        Assert.Empty(Leftovers());
        Assert.Null(_registry.UnfinishedRestores.Find(Server));
    }

    [Fact]
    public async Task A_server_that_appears_while_files_are_replaced_leaves_the_restore_unfinished()
    {
        var (job, archive) = await BackUpAsync();
        var looks = 0;
        _processes = () => Interlocked.Increment(ref looks) > 2 ? [ServerInFolder()] : [];

        await Assert.ThrowsAsync<InvalidOperationException>(() => _backups.RestoreAsync(job, archive, Server));

        Assert.NotNull(_registry.UnfinishedRestores.Find(Server));
    }

    [Fact]
    public async Task A_restore_into_an_empty_folder_works()
    {
        var (job, archive) = await BackUpAsync();
        var target = Path.Combine(_root, "new", "place");

        await _backups.RestoreAsync(job, archive, target);

        Assert.Equal("backup", await File.ReadAllTextAsync(Path.Combine(target, "world", "level.dat")));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Linked_files_and_file_modes_survive()
    {
        if (OperatingSystem.IsWindows()) return; // no modes, and links need a privilege there
        var (job, archive) = await BackUpAsync();
        var elsewhere = Path.Combine(_root, "elsewhere.dat");
        File.Move(Level, elsewhere);
        File.CreateSymbolicLink(Level, elsewhere);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(elsewhere, mode);

        await _backups.RestoreAsync(job, archive, Server);

        Assert.NotNull(new FileInfo(Level).LinkTarget);
        Assert.Equal("backup", await File.ReadAllTextAsync(elsewhere));
        Assert.Equal(mode, File.GetUnixFileMode(elsewhere));
    }
}
