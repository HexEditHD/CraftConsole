using CraftConsole.Core.Models;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>Starts, stops, restarts and a panel shutdown that land on top of each other.</summary>
[Collection(nameof(FakeServerCollection))]
public class OverlappingStartStopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-overlap-" + Guid.NewGuid());
    private readonly ServerRegistry _registry;

    public OverlappingStartStopTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", "1500");
        Directory.CreateDirectory(_root);

        var settings = new SettingsHolder(_root);
        var secrets = new RconSecretStore(
            settings, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        _registry = new ServerRegistry(
            new EventBroker(), settings, new HttpClient(), NullLoggerFactory.Instance, secrets);
    }

    public void Dispose()
    {
        _registry.DisposeAllAsync().GetAwaiter().GetResult();
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", null);
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private ServerProfile Profile(string folder)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        return FakeServer.Profile(dir);
    }

    private static async Task UntilAsync(ServerSupervisor server, ServerStatus status)
    {
        for (var i = 0; i < 600 && server.Status != status; i++) await Task.Delay(25);
        Assert.Equal(status, server.Status);
    }

    private async Task<(ServerSupervisor Server, ServerProfile Profile)> RunningAsync(string folder)
    {
        var profile = Profile(folder);
        var server = _registry.GetOrCreate(profile.Id);
        await server.StartAsync(profile);
        await UntilAsync(server, ServerStatus.Running);
        return (server, profile);
    }

    [Fact]
    public async Task A_start_while_stopping_is_refused_and_the_stop_still_finishes()
    {
        var (server, profile) = await RunningAsync("a");
        var stop = server.StopAsync();
        await UntilAsync(server, ServerStatus.Stopping);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(profile));

        Assert.Contains("still stopping", ex.Message);
        await stop;
        await UntilAsync(server, ServerStatus.Stopped);
        await server.StartAsync(profile);
        await UntilAsync(server, ServerStatus.Running);
    }

    [Fact]
    public async Task A_second_stop_waits_for_the_server_to_exit()
    {
        var (server, _) = await RunningAsync("a");
        var first = server.StopAsync();
        await UntilAsync(server, ServerStatus.Stopping);

        await server.StopAsync();

        await UntilAsync(server, ServerStatus.Stopped);
        await first;
    }

    /// <summary>A start that lands as the server exits used to dispose the process being waited on.</summary>
    [Fact]
    public async Task A_stop_returns_promptly_even_when_a_start_follows_it_immediately()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", null);
        var (server, profile) = await RunningAsync("a");

        for (var round = 0; round < 15; round++)
        {
            var stop = Task.Run(() => server.StopAsync());
            while (server.Status is not (ServerStatus.Stopped or ServerStatus.Crashed)) await Task.Yield();
            await server.StartAsync(profile);

            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            await UntilAsync(server, ServerStatus.Running);
        }
    }

    [Fact]
    public async Task A_stop_as_the_server_becomes_ready_always_ends_stopped()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", null);
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "0");
        var profile = Profile("a");
        var server = _registry.GetOrCreate(profile.Id);

        for (var round = 0; round < 15; round++)
        {
            await server.StartAsync(profile);
            while (server.ConsoleSnapshot().Count(e => e.Message.StartsWith("Preparing start")) <= round) await Task.Yield();
            await server.StopAsync();

            Assert.Equal(ServerStatus.Stopped, server.Status);
        }
    }

    [Fact]
    public async Task A_command_missing_from_the_request_is_ignored()
    {
        var (server, _) = await RunningAsync("a");

        await server.SendCommandAsync(null!);

        Assert.Equal(ServerStatus.Running, server.Status);
    }

    [Fact]
    public async Task A_restart_under_way_does_not_start_a_server_after_shutdown()
    {
        var (server, _) = await RunningAsync("a");
        var restart = server.RestartAsync();
        await UntilAsync(server, ServerStatus.Stopped); // now in its pause before starting

        await _registry.DisposeAllAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => restart);
        Assert.Null(server.ProcessId);
    }

    [Fact]
    public async Task Nothing_new_starts_once_the_panel_is_shutting_down()
    {
        await _registry.DisposeAllAsync();
        var profile = Profile("late");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _registry.GetOrCreate(profile.Id).StartAsync(profile));
    }

    [Fact]
    public async Task Two_profiles_cannot_run_in_one_folder()
    {
        await RunningAsync("shared");
        var second = Profile("shared");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _registry.GetOrCreate(second.Id).StartAsync(second));

        Assert.Contains("already running under the profile", ex.Message);
    }
}
