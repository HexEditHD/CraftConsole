using System.Diagnostics;
using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;
using CraftConsole.Infrastructure.Config;
using CraftConsole.Tests.Rcon;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>
/// The panel meeting a server it did not start: a real separate process, launched here
/// the way a previous panel would have, then found, adopted and followed.
/// </summary>
[Collection(nameof(FakeServerCollection))]
public sealed class AttachToRunningServerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-attach-" + Guid.NewGuid());
    private readonly string _dir;
    private Process _server;
    private readonly ProfilesService _profiles;
    private readonly ServerRegistry _registry;
    private readonly RunningServersService _running;

    public AttachToRunningServerTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");

        _dir = Path.Combine(_root, "survival world");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "eula.txt"), "eula=true\n");
        File.WriteAllText(Path.Combine(_dir, "server.properties"), "enable-rcon=false\n");

        var start = new ProcessStartInfo(FakeServer.Path, ["-Xms256M", "-Xmx768M", "-jar", "paper-1.21.4.jar", "nogui"])
        {
            WorkingDirectory = _dir, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        start.Environment["CRAFTCONSOLE_FAKE_LOG"] = "1";
        _server = Process.Start(start)!;
        _server.BeginOutputReadLine();

        var settings = new SettingsHolder(Path.Combine(_root, "appdata"));
        var secrets = new RconSecretStore(
            settings,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        // The fake isn't called "java", so name its process instead of scanning for it.
        // Everything read about that process is still the real thing.
        var detector = new RunningServerDetector(
            () => JavaProcessInspector.Inspect(_server.Id) is { } p ? [p] : []);
        _profiles = new ProfilesService(settings, secrets);
        _registry = new ServerRegistry(
            new EventBroker(), settings, new HttpClient(), NullLoggerFactory.Instance, secrets, detector);
        _running = new RunningServersService(
            detector, _profiles, _registry, NullLogger<RunningServersService>.Instance);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // xUnit 2 never calls IAsyncDisposable on a test class, which would leave the servers running.
    public async Task DisposeAsync()
    {
        await _registry.DisposeAllAsync();
        if (!_server.HasExited) _server.Kill();
        await _server.WaitForExitAsync();
        _server.Dispose();
        _running.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 15 seconds.");
            await Task.Delay(25);
        }
    }

    private string LogFile => Path.Combine(_dir, "logs", "latest.log");

    private Task WaitForLogAsync(string text) => WaitAsync(() =>
    {
        if (!File.Exists(LogFile)) return false;
        using var reader = new StreamReader(
            new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Contains(text);
    });

    private async Task<ServerSupervisor> AdoptAsync()
    {
        await WaitForLogAsync("Done (");
        var profile = await _running.AdoptAsync(_server.Id);
        return _registry.TryGet(profile.Id)!;
    }

    private static bool Shows(ServerSupervisor sup, string text)
        => sup.ConsoleSnapshot().Any(e => e.Message.Contains(text));

    [Fact]
    public async Task Adopting_creates_a_profile_from_the_process_and_catches_up_on_its_log()
    {
        await WaitForLogAsync("Done (");
        _server.StandardInput.WriteLine("fake error");
        _server.StandardInput.WriteLine("fake join");
        await WaitForLogAsync("joined the game");

        var found = Assert.Single(await _running.ListAsync());
        Assert.Null(found.ProfileId);

        var sup = await AdoptAsync();

        var profile = Assert.Single(await _profiles.ListAsync());
        Assert.Equal("survival world", profile.Name);
        Assert.True(RunningServerDetector.SameDirectory(_dir, profile.WorkingDirectory));
        Assert.Equal("paper-1.21.4.jar", Path.GetFileName(profile.JarPath));
        Assert.Equal((256, 768), (profile.MinRamMb, profile.MaxRamMb));
        Assert.Equal(profile.Id, (await _profiles.GetActiveAsync())!.Id);

        Assert.True(sup.IsAttached);
        Assert.Equal(ServerStatus.Running, sup.Status);
        Assert.Equal(_server.Id, sup.ProcessId);
        Assert.True((sup.StartedAt!.Value - _server.StartTime).Duration() < TimeSpan.FromSeconds(2));
        Assert.True(Shows(sup, "Starting minecraft server version 1.21.4"));
        Assert.Single(sup.PlayersSnapshot());
        Assert.Empty(sup.IssuesSnapshot()); // old errors aren't news

        // And it keeps following.
        _server.StandardInput.WriteLine("fake leave");
        await WaitAsync(() => sup.PlayersSnapshot().Count == 0);

        Assert.Empty(await _running.ListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _running.AdoptAsync(_server.Id));
    }

    [Fact]
    public async Task Closing_the_panel_leaves_the_server_running()
    {
        await AdoptAsync();
        await _registry.DisposeAllAsync();
        await Task.Delay(300);
        Assert.False(_server.HasExited);
    }

    [Fact]
    public async Task A_panel_that_already_has_the_profile_reconnects_at_startup()
    {
        await WaitForLogAsync("Done (");
        var profile = await _profiles.AddAsync(new ServerProfile
        {
            Name = "Mine", JavaPath = FakeServer.Path, WorkingDirectory = _dir,
            JarPath = Path.Combine(_dir, "paper-1.21.4.jar"),
        });

        await _running.StartAsync(CancellationToken.None);

        await WaitAsync(() => _registry.TryGet(profile.Id) is { IsAttached: true, Status: ServerStatus.Running });
        Assert.Single(await _profiles.ListAsync());

        // Nor can a second profile for the folder start a second copy.
        var twin = await _profiles.AddAsync(new ServerProfile
        {
            Name = "Twin", JavaPath = FakeServer.Path, WorkingDirectory = _dir, JarPath = profile.JarPath,
        });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _registry.GetOrCreate(twin.Id).StartAsync(twin));
        Assert.Contains("Mine", ex.Message);
    }

    [Fact]
    public async Task Without_rcon_commands_are_refused_with_the_reason()
    {
        var sup = await AdoptAsync();
        Assert.False(sup.Capabilities.CanSendCommands);

        await sup.SendCommandAsync("list");

        Assert.True(Shows(sup, ServerSupervisor.NoCommandsReason));
    }

    /// <summary>
    /// Swaps in a server launched the way the panel does, then closes the launcher's ends of
    /// its pipes, which is all a killed panel leaves behind.
    /// </summary>
    private async Task RelaunchAndAbandonAsync()
    {
        await WaitForLogAsync("Done (");
        _server.Kill();
        await _server.WaitForExitAsync();
        _server.Dispose();
        File.Delete(LogFile);

        var start = new ProcessStartInfo(FakeServer.Path, "-Xms256M -Xmx768M -Dmotd=\"it's $HOME\" -jar \"paper 1.21.4.jar\" nogui")
        {
            WorkingDirectory = _dir, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        start.Environment["CRAFTCONSOLE_FAKE_LOG"] = "1";
        _server = new Process { StartInfo = start };
        ConsolePipe.Start(_server);
        await WaitForLogAsync("Done (");
        _server.StandardInput.Close();
        _server.StandardOutput.Close();
        await Task.Delay(300);
        Assert.False(_server.HasExited); // an ordinary pipe would have ended it
    }

    [Fact]
    public async Task A_server_whose_panel_died_takes_commands_without_rcon()
    {
        await RelaunchAndAbandonAsync();
        Assert.Equal(
            ["-Xms256M", "-Xmx768M", "-Dmotd=it's $HOME", "-jar", "paper 1.21.4.jar", "nogui"],
            JavaProcessInspector.Inspect(_server.Id)!.Arguments);

        var sup = await AdoptAsync();
        Assert.True(sup.Capabilities.CanSendCommands);
        await sup.SendCommandAsync("/list");
        await WaitAsync(() => Shows(sup, "There are 0 of a max of 20 players"));

        await sup.StopAsync();
        await _server.WaitForExitAsync();
        Assert.True(Shows(sup, "Saving worlds")); // only the "stop" command logs this, SIGTERM doesn't
        Assert.Equal(ServerStatus.Stopped, sup.Status);
    }

    [Fact]
    public async Task A_second_panel_dying_does_not_end_the_server_either()
    {
        await RelaunchAndAbandonAsync();
        await (await AdoptAsync()).SendCommandAsync("list");
        await _registry.DisposeAllAsync();
        await Task.Delay(300);

        Assert.False(_server.HasExited);
        await using var input = ConsolePipe.TryOpen(_server.Id);
        Assert.NotNull(input);
    }

    [Fact]
    public async Task With_rcon_commands_reach_the_server_and_replies_are_shown()
    {
        await using var rcon = new FakeRconServer("pw") { Replies = { ["list"] = "There are 3 players" } };
        File.WriteAllText(Path.Combine(_dir, "server.properties"),
            $"enable-rcon=true\nrcon.password=pw\nrcon.port={rcon.Port}\n");

        var sup = await AdoptAsync();
        Assert.True(sup.Capabilities.CanSendCommands);
        await sup.SendCommandAsync("/list");

        Assert.Contains("list", rcon.ReceivedCommands);
        Assert.True(Shows(sup, "There are 3 players"));
    }

    [Fact]
    public async Task A_server_that_dies_is_reported_as_crashed()
    {
        var sup = await AdoptAsync();
        _server.Kill();
        await WaitAsync(() => sup.Status == ServerStatus.Crashed);
        Assert.Null(sup.ProcessId);
        Assert.False(sup.IsAttached);
    }

    [Fact]
    public async Task A_server_stopped_from_elsewhere_is_not_a_crash()
    {
        var sup = await AdoptAsync();
        _server.StandardInput.WriteLine("stop");
        await WaitAsync(() => sup.Status is ServerStatus.Stopped or ServerStatus.Crashed);
        Assert.Equal(ServerStatus.Stopped, sup.Status);
        Assert.True(Shows(sup, "Stopping the server"));
    }

    [Fact]
    public async Task Restarting_shuts_it_down_cleanly_and_the_panel_owns_the_new_one()
    {
        if (OperatingSystem.IsWindows()) return; // needs SIGTERM or RCON

        var sup = await AdoptAsync();
        await sup.RestartAsync();
        await WaitAsync(() => sup.Status == ServerStatus.Running);

        Assert.True(_server.HasExited);
        Assert.Equal(0, _server.ExitCode); // shut down, not killed
        Assert.False(sup.IsAttached);
        Assert.NotEqual(_server.Id, sup.ProcessId);
        Assert.True(sup.Capabilities.CanSendCommands);
    }

    [Fact]
    public async Task The_log_is_followed_even_after_another_start_attempt_replaced_it()
    {
        if (!OperatingSystem.IsLinux()) return;

        await WaitForLogAsync("Done (");
        File.Delete(LogFile);
        File.WriteAllText(LogFile, "[10:00:00] [ServerMain/ERROR]: Failed to start the minecraft server\n");

        var profile = await _running.AdoptAsync(_server.Id);
        var sup = _registry.TryGet(profile.Id)!;

        Assert.True(Shows(sup, "Done ("));
        Assert.False(Shows(sup, "Failed to start"));
        _server.StandardInput.WriteLine("fake chat");
        await WaitAsync(() => Shows(sup, "hello world"));
    }
}
