using CraftConsole.Core.Models;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>
/// Crash auto-restart, driven against the real fake-server process. Shares
/// FakeServerCollection because the fake's mode is read from a process-wide
/// environment variable.
/// </summary>
[Collection(nameof(FakeServerCollection))]
public class ServerSupervisorAutoRestartTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _dir;
        public ServerSupervisor Supervisor { get; }
        public ServerProfile Profile { get; }

        public Rig(string mode, bool autoRestart, TimeSpan? backoff = null)
        {
            _dir = Path.Combine(Path.GetTempPath(), "cc-autorestart-" + Guid.NewGuid());
            Directory.CreateDirectory(_dir);
            Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", mode);
            Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");

            var settings = new SettingsHolder(_dir);
            var secrets = new RconSecretStore(
                settings,
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "dpkeys"))),
                NullLogger<RconSecretStore>.Instance);

            Supervisor = new ServerSupervisor(
                Guid.NewGuid(), new EventBroker(), settings, new HttpClient(),
                NullLogger<ServerSupervisor>.Instance, secrets)
            {
                RestartBackoff = [backoff ?? TimeSpan.FromMilliseconds(100)],
            };

            Profile = FakeServer.Profile(_dir);
            Profile.AutoRestartOnCrash = autoRestart;
        }

        public bool Console(string fragment)
            => Supervisor.ConsoleSnapshot().Any(e => e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

        public async Task WaitAsync(Func<bool> condition, string because, int timeoutMs = 15_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            throw new TimeoutException(
                $"Timed out waiting for: {because}. Status {Supervisor.Status}. Console:\n" +
                string.Join("\n", Supervisor.ConsoleSnapshot().Select(e => e.Message)));
        }

        public async ValueTask DisposeAsync()
        {
            await Supervisor.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { /* child may still hold a handle */ }
        }
    }

    private static int CountOf(Rig rig, string fragment)
        => rig.Supervisor.ConsoleSnapshot().Count(e => e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task A_crash_after_reaching_Running_restarts_the_server()
    {
        await using var rig = new Rig("normal", autoRestart: true);
        await rig.Supervisor.StartAsync(rig.Profile);
        await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Running, "first Running");
        var firstPid = rig.Supervisor.ProcessId;

        await rig.Supervisor.SendCommandAsync("crash");

        await rig.WaitAsync(() => rig.Console("restarting in"), "auto-restart notice");
        await rig.WaitAsync(
            () => rig.Supervisor.Status == ServerStatus.Running && rig.Supervisor.ProcessId != firstPid,
            "Running again in a new process");
    }

    [Fact]
    public async Task Without_the_flag_a_crash_is_not_restarted()
    {
        await using var rig = new Rig("normal", autoRestart: false);
        await rig.Supervisor.StartAsync(rig.Profile);
        await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Running, "Running");

        await rig.Supervisor.SendCommandAsync("crash");
        await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Crashed, "Crashed");
        await Task.Delay(500);

        Assert.Equal(ServerStatus.Crashed, rig.Supervisor.Status);
        Assert.False(rig.Console("restarting in"));
    }

    [Fact]
    public async Task A_crash_during_boot_is_not_restarted()
    {
        // "crash" mode dies before ever reporting ready — a bad jar or Java path
        // would otherwise loop forever.
        await using var rig = new Rig("crash", autoRestart: true);
        await rig.Supervisor.StartAsync(rig.Profile);

        await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Crashed, "Crashed");
        await Task.Delay(500);

        Assert.Equal(ServerStatus.Crashed, rig.Supervisor.Status);
        Assert.False(rig.Console("restarting in"));
    }

    [Fact]
    public async Task Auto_restart_gives_up_after_three_crashes()
    {
        await using var rig = new Rig("normal", autoRestart: true);
        await rig.Supervisor.StartAsync(rig.Profile);

        for (var crash = 1; crash <= ServerSupervisor.MaxCrashesInWindow; crash++)
        {
            await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Running, $"Running before crash {crash}");
            await rig.Supervisor.SendCommandAsync("crash");

            if (crash < ServerSupervisor.MaxCrashesInWindow)
                await rig.WaitAsync(() => CountOf(rig, "restarting in") == crash, $"restart notice {crash}");
        }

        await rig.WaitAsync(() => rig.Console("Auto-restart stopped after 3 crashes"), "give-up message");
        await Task.Delay(400);
        Assert.Equal(ServerStatus.Crashed, rig.Supervisor.Status);
    }

    [Fact]
    public async Task A_manual_stop_cancels_a_pending_restart()
    {
        await using var rig = new Rig("normal", autoRestart: true, backoff: TimeSpan.FromMilliseconds(600));
        await rig.Supervisor.StartAsync(rig.Profile);
        await rig.WaitAsync(() => rig.Supervisor.Status == ServerStatus.Running, "Running");

        await rig.Supervisor.SendCommandAsync("crash");
        await rig.WaitAsync(() => rig.Console("restarting in"), "auto-restart notice");
        await rig.Supervisor.StopAsync();

        await Task.Delay(1200);
        Assert.NotEqual(ServerStatus.Running, rig.Supervisor.Status);
        Assert.NotEqual(ServerStatus.Starting, rig.Supervisor.Status);
    }

    [Fact]
    public async Task WaitForConsoleAsync_completes_on_a_matching_line_and_times_out_otherwise()
    {
        await using var rig = new Rig("normal", autoRestart: false);

        var hit = rig.Supervisor.WaitForConsoleAsync(e => e.Message.Contains("ping"), TimeSpan.FromSeconds(5));
        rig.Supervisor.SimulateOutput("[10:00:00] [Server thread/INFO]: ping");
        Assert.True(await hit);

        var miss = await rig.Supervisor.WaitForConsoleAsync(e => e.Message.Contains("never"), TimeSpan.FromMilliseconds(100));
        Assert.False(miss);
    }
}
