using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Servers;

[Collection(nameof(FakeServerCollection))]
public class StopAllServersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-stop-all-" + Guid.NewGuid());

    public StopAllServersTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", "1500");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_STOP_MS", null);
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Every_server_is_told_to_stop_before_any_has_finished()
    {
        Directory.CreateDirectory(_root);
        var settings = new SettingsHolder(_root);
        var secrets = new RconSecretStore(
            settings, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dpkeys"))),
            NullLogger<RconSecretStore>.Instance);
        var broker = new EventBroker();
        var registry = new ServerRegistry(broker, settings, new HttpClient(), NullLoggerFactory.Instance, secrets);

        List<ServerSupervisor> servers = [];
        for (var i = 0; i < 3; i++)
        {
            var dir = Path.Combine(_root, "server" + i);
            Directory.CreateDirectory(dir);
            var server = registry.GetOrCreate(Guid.NewGuid());
            await server.StartAsync(FakeServer.Profile(dir));
            servers.Add(server);
        }
        for (var i = 0; i < 400 && servers.Any(s => s.Status != ServerStatus.Running); i++) await Task.Delay(25);
        Assert.All(servers, s => Assert.Equal(ServerStatus.Running, s.Status));

        var (reader, subscription) = broker.Subscribe();
        using var _ = subscription;
        await registry.DisposeAllAsync();

        List<string> statuses = [];
        while (reader.TryRead(out var payload))
            if (payload.Event == "status")
                statuses.Add(System.Text.Json.JsonDocument.Parse(payload.Json).RootElement.GetProperty("status").GetString()!);

        Assert.Equal(3, statuses.Count(s => s == "Stopping"));
        Assert.Equal(3, statuses.Count(s => s == "Stopped"));
        Assert.True(statuses.LastIndexOf("Stopping") < statuses.IndexOf("Stopped"), string.Join(", ", statuses));
    }

    /// <summary>The .deb service is given 120 seconds to stop; see TimeoutStopSec in its unit file.</summary>
    [Fact]
    public void One_servers_worst_case_fits_in_the_services_stop_timeout()
        => Assert.True(ServerProcessManager.DefaultStopTimeout + ServerProcessManager.KillGracePeriod
            <= TimeSpan.FromSeconds(110));
}
