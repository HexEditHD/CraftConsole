using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CraftConsole.Core.Models;
using CraftConsole.Web;
using CraftConsole.Web.Api;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>A restore must be refused for the server it writes into, whichever one is selected.</summary>
[Collection(nameof(FakeServerCollection))]
public class RestoreOverRunningServerTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-restore-" + Guid.NewGuid());
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public RestoreOverRunningServerTests()
    {
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_MODE", "normal");
        Environment.SetEnvironmentVariable("CRAFTCONSOLE_FAKE_BOOT_MS", "60");
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(DataPath.EnvironmentVariable, Path.Combine(_root, "data"));
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var auth = _factory.Services.GetRequiredService<AuthService>();
        auth.SetupAdminAsync("test-password-not-real").GetAwaiter().GetResult();
        _client.DefaultRequestHeaders.Add("Cookie", $"{AuthApi.CookieName}={auth.CreateSession(auth.ListUsers()[0].Id)}");
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.Services.GetRequiredService<ServerRegistry>().DisposeAllAsync();
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable(DataPath.EnvironmentVariable, null);
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Only_the_server_being_written_to_has_to_be_stopped()
    {
        var folder = Path.Combine(_root, "live");
        var world = Path.Combine(folder, "world");
        Directory.CreateDirectory(world);
        var level = Path.Combine(world, "level.dat");
        await File.WriteAllTextAsync(level, "OLD");

        var profiles = _factory.Services.GetRequiredService<ProfilesService>();
        var other = await profiles.AddAsync(FakeServer.Profile(Path.Combine(_root, "other")));
        var profile = await profiles.AddAsync(FakeServer.Profile(folder));
        await profiles.SetActiveAsync(other.Id);

        var backups = _factory.Services.GetRequiredService<BackupService>();
        var job = await backups.AddAsync(new BackupJob
        {
            Name = "b", SourcePaths = [world], DestinationPath = Path.Combine(_root, "bk"), ServerId = profile.Id,
        });
        await backups.RunAsync(job.Id);
        var archive = (await backups.ListArchivesAsync(job.Id))![0].FileName;

        var server = _factory.Services.GetRequiredService<ServerRegistry>().GetOrCreate(profile.Id);
        await server.StartAsync(profile);
        for (var i = 0; i < 400 && server.Status != ServerStatus.Running; i++) await Task.Delay(25);
        await File.WriteAllTextAsync(level, "NEWER");

        Task<HttpResponseMessage> Restore(string target)
            => _client.PostAsJsonAsync($"/api/backups/{job.Id}/restore", new { archive, targetDirectory = target });

        var refused = await Restore(folder);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Stop", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Restore(world)).StatusCode);
        Assert.Equal("NEWER", await File.ReadAllTextAsync(level));

        Assert.Equal(HttpStatusCode.NoContent, (await Restore(Path.Combine(_root, "live-copy"))).StatusCode);

        await server.StopAsync();
        for (var i = 0; i < 400 && server.Status != ServerStatus.Stopped; i++) await Task.Delay(25);
        Assert.Equal(HttpStatusCode.NoContent, (await Restore(folder)).StatusCode);
        Assert.Equal("OLD", await File.ReadAllTextAsync(level));
    }
}
