using System.IO.Compression;
using CraftConsole.Core.Models;
using CraftConsole.Tests.Servers;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>
/// A backup of a running server pauses world saving around the zip. Uses the
/// real fake-server process, so it shares FakeServerCollection.
/// </summary>
[Collection(nameof(FakeServerCollection))]
public class BackupLiveServerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-backup-live-" + Guid.NewGuid());
    private readonly ServerRegistry _registry;
    private readonly BackupService _backups;

    public BackupLiveServerTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");

        var broker = new EventBroker();
        var settings = new SettingsHolder(Path.Combine(_root, "appdata"));
        var secrets = new RconSecretStore(
            settings,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        _registry = new ServerRegistry(broker, settings, new HttpClient(), NullLoggerFactory.Instance, secrets);
        _backups = new BackupService(broker, settings, NullLogger<BackupService>.Instance, _registry);
    }

    [Fact]
    public async Task Backing_up_a_running_server_pauses_saving_around_the_zip()
    {
        var serverId = Guid.NewGuid();
        var supervisor = _registry.GetOrCreate(serverId);
        var profile = FakeServer.Profile(Path.Combine(_root, "server"));
        Directory.CreateDirectory(profile.WorkingDirectory);
        File.WriteAllText(Path.Combine(profile.WorkingDirectory, "level.dat"), "level");

        await supervisor.StartAsync(profile);
        await WaitAsync(() => supervisor.Status == ServerStatus.Running);

        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "Live",
            SourcePaths = [Path.Combine(profile.WorkingDirectory, "level.dat")],
            DestinationPath = Path.Combine(_root, "out"),
            ServerId = serverId,
        });

        Assert.True(await _backups.RunAsync(job.Id));

        // Wait for the fake to acknowledge save-on, which is sent last.
        await WaitAsync(() => supervisor.ConsoleSnapshot().Any(e => e.Message.Contains("saving is now enabled")));

        var sent = supervisor.ConsoleSnapshot()
            .Select(e => e.Message).Where(m => m.StartsWith("> ", StringComparison.Ordinal)).ToList();
        Assert.Equal(["> save-off", "> save-all flush", "> save-on"], sent);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "out"), "*.zip"));
    }

    [Theory]
    [InlineData("1.8.8", false)]
    [InlineData("1.9.4", false)]
    [InlineData("1.10", true)]
    [InlineData("1.21.4", true)]
    [InlineData("26.4.1", true)]
    [InlineData("26.4-rc-2", true)]
    [InlineData("", true)]
    public void Old_versions_are_not_sent_a_flush_they_freeze_on(string version, bool canFlush)
        => Assert.Equal(canFlush, BackupService.CanFlush(version));

    [Fact]
    public async Task A_stopped_server_is_left_alone()
    {
        var serverId = Guid.NewGuid();
        var supervisor = _registry.GetOrCreate(serverId);
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "a.txt"), "a");

        var job = await _backups.AddAsync(new BackupJob
        {
            Name = "Idle",
            SourcePaths = [Path.Combine(_root, "src", "a.txt")],
            DestinationPath = Path.Combine(_root, "out"),
            ServerId = serverId,
        });

        Assert.True(await _backups.RunAsync(job.Id));

        Assert.DoesNotContain(supervisor.ConsoleSnapshot(), e => e.Message.StartsWith("> save", StringComparison.Ordinal));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "out"), "*.zip"));
    }

    private static async Task WaitAsync(Func<bool> condition, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Condition not met in time.");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // xUnit 2 never calls IAsyncDisposable on a test class, which would leave the servers running.
    public async Task DisposeAsync()
    {
        await _registry.DisposeAllAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* child may linger */ }
    }
}
