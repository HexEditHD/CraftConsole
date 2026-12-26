using System.Net;
using System.Text;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Config;
using CraftConsole.Infrastructure.Http;
using CraftConsole.Tests.Servers;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.CurseForge;

/// <summary>See ModrinthServiceTests' own doc comment for why this shares FakeServerCollection.</summary>
[Collection(nameof(FakeServerCollection))]
public class CurseForgeServiceTests
{
    // ── HTTP stub ────────────────────────────────────────────────────────
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<Uri> RequestUris { get; } = [];

        public StubHandler Json(string body)
        {
            _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
            return this;
        }

        public StubHandler Bytes(string content)
        {
            _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content)),
            });
            return this;
        }

        public StubHandler Status(HttpStatusCode code)
        {
            _responses.Enqueue(() => new HttpResponseMessage(code));
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestUris.Add(request.RequestUri!);
            return Task.FromResult(_responses.Dequeue()());
        }
    }

    private static string QueryParam(Uri uri, string name)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            var kv = pair.Split('=', 2);
            if (kv[0] == name) return Uri.UnescapeDataString(kv[1]);
        }
        throw new InvalidOperationException($"Query param '{name}' not found in {uri}");
    }

    private static async Task<CurseForgeSecretStore> NewApiKeyStoreAsync(SettingsHolder settings, string? apiKey)
    {
        var store = new CurseForgeSecretStore(
            settings,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(settings.AppDataPath, "dpkeys"))),
            NullLogger<CurseForgeSecretStore>.Instance);
        if (apiKey is not null) await store.SetAsync(apiKey);
        return store;
    }

    private static CurseForgeService NewService(StubHandler handler, CurseForgeSecretStore apiKey, SettingsHolder settings)
    {
        var http = new HttpClient(handler);
        return new CurseForgeService(new CurseForgeClient(http), new DownloadService(http), apiKey, settings);
    }

    // ── A started supervisor, backed by the fake server ─────────────────
    // Same reasoning as ModrinthServiceTests.StartedSupervisor.
    private sealed class StartedSupervisor : IAsyncDisposable
    {
        public ServerSupervisor Supervisor { get; }
        public SettingsHolder Settings { get; }
        public CurseForgeSecretStore ApiKey { get; }
        public string WorkingDirectory { get; }

        private StartedSupervisor(ServerSupervisor sup, SettingsHolder settings, CurseForgeSecretStore apiKey, string dir)
        {
            Supervisor = sup;
            Settings = settings;
            ApiKey = apiKey;
            WorkingDirectory = dir;
        }

        public static async Task<StartedSupervisor> CreateAsync(ServerType type, string minecraftVersion = "", string? apiKey = "test-key")
        {
            var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-test-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);

            var settings = new SettingsHolder(dir);
            var secrets = new RconSecretStore(
                settings,
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir, "dpkeys"))),
                NullLogger<RconSecretStore>.Instance);

            var sup = new ServerSupervisor(
                Guid.NewGuid(), new EventBroker(), settings, new HttpClient(), NullLogger<ServerSupervisor>.Instance, secrets);

            var profile = FakeServer.Profile(dir);
            profile.Type = type;
            profile.MinecraftVersion = minecraftVersion;
            await sup.StartAsync(profile);

            var keyStore = await NewApiKeyStoreAsync(settings, apiKey);
            return new StartedSupervisor(sup, settings, keyStore, dir);
        }

        public async ValueTask DisposeAsync()
        {
            await Supervisor.DisposeAsync();
            try { Directory.Delete(WorkingDirectory, recursive: true); } catch { /* best-effort */ }
        }
    }

    // ── ServerType → CurseForge class/loader ─────────────────────────────

    [Theory]
    [InlineData(ServerType.Paper, "5", null)]
    [InlineData(ServerType.Purpur, "5", null)]
    [InlineData(ServerType.Spigot, "5", null)]
    [InlineData(ServerType.Fabric, "6", "4")]
    [InlineData(ServerType.Forge, "6", "1")]
    [InlineData(ServerType.NeoForge, "6", "6")]
    public async Task Search_maps_each_server_type_to_its_CurseForge_class_and_loader(
        ServerType type, string expectedClassId, string? expectedModLoaderType)
    {
        var handler = new StubHandler().Json("""{"data":[],"pagination":{"totalCount":0}}""");
        var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid());
        var settings = new SettingsHolder(dir);
        var apiKey = await NewApiKeyStoreAsync(settings, "test-key");
        var service = NewService(handler, apiKey, settings);
        var profile = new ServerProfile { Name = "x", Type = type, MinecraftVersion = "" };

        await service.SearchAsync(profile, "query", 0, 20, CancellationToken.None);

        var uri = handler.RequestUris[0];
        Assert.Equal(expectedClassId, QueryParam(uri, "classId"));
        if (expectedModLoaderType is null)
            Assert.DoesNotContain("modLoaderType", uri.Query);
        else
            Assert.Equal(expectedModLoaderType, QueryParam(uri, "modLoaderType"));
    }

    [Fact]
    public async Task Search_returns_nothing_for_Vanilla_without_making_a_request()
    {
        var handler = new StubHandler(); // no responses queued — a call would throw
        var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid());
        var settings = new SettingsHolder(dir);
        var apiKey = await NewApiKeyStoreAsync(settings, "test-key");
        var service = NewService(handler, apiKey, settings);
        var profile = new ServerProfile { Name = "x", Type = ServerType.Vanilla };

        var result = await service.SearchAsync(profile, "query", 0, 20, CancellationToken.None);

        Assert.Empty(result.Hits);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task Search_throws_when_no_api_key_is_configured()
    {
        var handler = new StubHandler(); // no responses queued — a call would throw
        var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid());
        var settings = new SettingsHolder(dir);
        var apiKey = await NewApiKeyStoreAsync(settings, apiKey: null);
        var service = NewService(handler, apiKey, settings);
        var profile = new ServerProfile { Name = "x", Type = ServerType.Paper };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SearchAsync(profile, "query", 0, 20, CancellationToken.None));

        Assert.Contains("API key", ex.Message);
        Assert.Empty(handler.RequestUris);
    }

    // ── Guard clauses that don't need a started supervisor ───────────────

    [Fact]
    public async Task Install_throws_when_the_server_has_never_been_started()
    {
        var handler = new StubHandler();
        var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid());
        var settings = new SettingsHolder(dir);
        var apiKey = await NewApiKeyStoreAsync(settings, "test-key");
        var service = NewService(handler, apiKey, settings);
        var sup = new ServerSupervisor(
            Guid.NewGuid(), new EventBroker(), settings, new HttpClient(),
            NullLogger<ServerSupervisor>.Instance,
            new RconSecretStore(settings, DataProtectionProvider.Create(new DirectoryInfo(dir)), NullLogger<RconSecretStore>.Instance));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync(sup, modId: 1, fileId: 1, includeDependencies: false, CancellationToken.None));

        Assert.Equal("No server has been started yet.", ex.Message);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task Remove_returns_false_for_a_mod_that_was_never_tracked()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid());
        var settings = new SettingsHolder(dir);
        var apiKey = await NewApiKeyStoreAsync(settings, "test-key");
        var service = NewService(new StubHandler(), apiKey, settings);
        var sup = new ServerSupervisor(
            Guid.NewGuid(), new EventBroker(), settings, new HttpClient(),
            NullLogger<ServerSupervisor>.Instance,
            new RconSecretStore(settings, DataProtectionProvider.Create(new DirectoryInfo(dir)), NullLogger<RconSecretStore>.Instance));

        Assert.False(await service.RemoveAsync(sup, modId: 999));
    }

    // ── Install / dependency confirmation / remove, against a real profile ─

    [Fact]
    public async Task Install_rejects_a_Vanilla_profile_which_has_no_plugin_or_mod_system()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Vanilla);
        var service = NewService(new StubHandler(), started.ApiKey, started.Settings);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync(started.Supervisor, 1, 1, includeDependencies: false, CancellationToken.None));

        Assert.Contains("Vanilla", ex.Message);
        Assert.Contains("no plugin or mod system", ex.Message);
    }

    [Fact]
    public async Task Install_with_no_dependencies_writes_the_jar_into_plugins_and_tracks_it()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":["1.21.4"]}}
            """;
        var handler = new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        var result = await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        Assert.False(result.NeedsDependencyConfirmation);
        var installed = Assert.Single(result.Installed);
        Assert.Equal(12345, installed.ModId);
        Assert.Equal("My Plugin", installed.ModName);
        Assert.Equal("plugin.jar", installed.FileName);

        var jarPath = Path.Combine(started.WorkingDirectory, "plugins", "plugin.jar");
        Assert.True(File.Exists(jarPath));
        Assert.Equal("hello", await File.ReadAllTextAsync(jarPath));

        var listed = Assert.Single(await service.ListInstalledAsync(started.Supervisor));
        Assert.Equal(12345, listed.ModId);
    }

    [Fact]
    public async Task Install_writes_a_mod_loaders_jar_into_mods_not_plugins()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"mymod.jar","downloadUrl":"https://cdn.example/mymod.jar","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Mod"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(started.WorkingDirectory, "mods", "mymod.jar")));
        Assert.False(Directory.Exists(Path.Combine(started.WorkingDirectory, "plugins")));
    }

    [Fact]
    public async Task Install_falls_back_to_the_download_url_endpoint_when_the_file_has_none()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        // downloadUrl omitted entirely — the author disabled third-party
        // downloads for this file's inline field, forcing the fallback lookup.
        const string fileBody = """{"data":{"id":999,"modId":12345,"fileName":"plugin.jar","fileLength":5,"gameVersions":[]}}""";
        var handler = new StubHandler()
            .Json(fileBody)
            .Json("""{"data":"https://cdn.example/resolved.jar"}""")
            .Bytes("hello")
            .Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        var result = await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        Assert.Single(result.Installed);
        Assert.True(File.Exists(Path.Combine(started.WorkingDirectory, "plugins", "plugin.jar")));
    }

    [Fact]
    public async Task Install_throws_a_clear_error_when_no_download_url_can_be_resolved()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """{"data":{"id":999,"modId":12345,"fileName":"plugin.jar","fileLength":5,"gameVersions":[]}}""";
        var handler = new StubHandler().Json(fileBody).Json("""{"data":null}"""); // fallback also empty
        var service = NewService(handler, started.ApiKey, started.Settings);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None));

        Assert.Contains("third-party downloads", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(started.WorkingDirectory, "plugins")));
    }

    [Fact]
    public async Task Install_needs_confirmation_for_a_required_dependency_and_installs_nothing_yet()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string mainFileBody = """
            {"data":{"id":999,"modId":100,"fileName":"main.jar","downloadUrl":"https://cdn.example/main.jar","fileLength":5,"gameVersions":[],
             "dependencies":[{"modId":200,"relationType":3}]}}
            """;
        var handler = new StubHandler().Json(mainFileBody).Json(FileListBody(888, modId: 200)).Json("""{"data":{"name":"Dependency Mod"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        var result = await service.InstallAsync(started.Supervisor, 100, 999, includeDependencies: false, CancellationToken.None);

        Assert.True(result.NeedsDependencyConfirmation);
        var dep = Assert.Single(result.RequiredDependencies);
        Assert.Equal(200, dep.ModId);
        Assert.Equal("Dependency Mod", dep.ModName);
        Assert.Empty(result.Installed);

        Assert.False(Directory.Exists(Path.Combine(started.WorkingDirectory, "plugins")));
        Assert.Empty(await service.ListInstalledAsync(started.Supervisor));
    }

    [Fact]
    public async Task Install_with_dependencies_confirmed_installs_both_the_file_and_its_dependency()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string mainFileBody = """
            {"data":{"id":999,"modId":100,"fileName":"main.jar","downloadUrl":"https://cdn.example/main.jar","fileLength":5,"gameVersions":[],
             "dependencies":[{"modId":200,"relationType":3}]}}
            """;
        const string depFilesBody = """
            {"data":[{"id":888,"modId":200,"fileName":"dep.jar","downloadUrl":"https://cdn.example/dep.jar","fileLength":3,"gameVersions":[]}]}
            """;
        var handler = new StubHandler()
            .Json(mainFileBody)
            .Json(depFilesBody)
            .Bytes("main-bytes")
            .Json("""{"data":{"name":"Main Plugin"}}""")
            .Bytes("dep-bytes")
            .Json("""{"data":{"name":"Dependency Mod"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        var result = await service.InstallAsync(started.Supervisor, 100, 999, includeDependencies: true, CancellationToken.None);

        Assert.False(result.NeedsDependencyConfirmation);
        Assert.Equal(2, result.Installed.Count);
        Assert.Contains(result.Installed, i => i.ModId == 100);
        Assert.Contains(result.Installed, i => i.ModId == 200);

        Assert.Equal("main-bytes", await File.ReadAllTextAsync(Path.Combine(started.WorkingDirectory, "plugins", "main.jar")));
        Assert.Equal("dep-bytes", await File.ReadAllTextAsync(Path.Combine(started.WorkingDirectory, "plugins", "dep.jar")));
        Assert.Equal(2, (await service.ListInstalledAsync(started.Supervisor)).Count);
    }

    [Fact]
    public async Task Reinstalling_the_same_mod_replaces_its_tracking_entry_rather_than_duplicating_it()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        string FileBody(int fileId) => $$$"""
            {"data":{"id":{{{fileId}}},"modId":100,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler()
            .Json(FileBody(1)).Bytes("v1-bytes").Json("""{"data":{"name":"My Plugin"}}""")
            .Json(FileBody(2)).Bytes("v2-bytes").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        await service.InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);
        await service.InstallAsync(started.Supervisor, 100, 2, includeDependencies: false, CancellationToken.None);

        var listed = Assert.Single(await service.ListInstalledAsync(started.Supervisor));
        Assert.Equal(2, listed.FileId);
        Assert.Equal("v2-bytes", await File.ReadAllTextAsync(Path.Combine(started.WorkingDirectory, "plugins", "plugin.jar")));
    }

    [Fact]
    public async Task Updating_to_a_differently_named_jar_deletes_the_one_it_replaces()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        string FileBody(int fileId, string fileName) => $$$"""
            {"data":{"id":{{{fileId}}},"modId":100,"fileName":"{{{fileName}}}","downloadUrl":"https://cdn.example/{{{fileName}}}","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler()
            .Json(FileBody(1, "plugin-1.0.0.jar")).Bytes("v1-bytes").Json("""{"data":{"name":"My Plugin"}}""")
            .Json(FileBody(2, "plugin-2.0.0.jar")).Bytes("v2-bytes").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        await service.InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);
        var result = await service.InstallAsync(started.Supervisor, 100, 2, includeDependencies: false, CancellationToken.None);

        Assert.Empty(result.Warnings);
        var pluginsDir = Path.Combine(started.WorkingDirectory, "plugins");
        Assert.False(File.Exists(Path.Combine(pluginsDir, "plugin-1.0.0.jar")));
        Assert.True(File.Exists(Path.Combine(pluginsDir, "plugin-2.0.0.jar")));
        var listed = Assert.Single(await service.ListInstalledAsync(started.Supervisor));
        Assert.Equal("plugin-2.0.0.jar", listed.FileName);
    }

    [Fact]
    public async Task Install_leaves_the_previous_jar_untouched_when_the_download_fails()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        string FileBody(int fileId, string fileName) => $$$"""
            {"data":{"id":{{{fileId}}},"modId":100,"fileName":"{{{fileName}}}","downloadUrl":"https://cdn.example/{{{fileName}}}","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler()
            .Json(FileBody(1, "plugin-1.0.0.jar")).Bytes("v1-bytes").Json("""{"data":{"name":"My Plugin"}}""")
            .Json(FileBody(2, "plugin-2.0.0.jar")).Status(HttpStatusCode.InternalServerError);
        var service = NewService(handler, started.ApiKey, started.Settings);
        await service.InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => service.InstallAsync(started.Supervisor, 100, 2, includeDependencies: false, CancellationToken.None));

        var pluginsDir = Path.Combine(started.WorkingDirectory, "plugins");
        Assert.Equal("v1-bytes", await File.ReadAllTextAsync(Path.Combine(pluginsDir, "plugin-1.0.0.jar")));
        Assert.Single(Directory.GetFiles(pluginsDir));
    }

    [Fact]
    public async Task Install_leaves_no_temporary_file_behind()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);

        await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        Assert.Single(Directory.GetFiles(Path.Combine(started.WorkingDirectory, "plugins")));
    }

    [Fact]
    public async Task Update_reports_a_warning_when_the_stale_jar_cannot_be_deleted()
    {
        if (!OperatingSystem.IsWindows()) return; // POSIX unlink succeeds on an open file

        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        string FileBody(int fileId, string fileName) => $$$"""
            {"data":{"id":{{{fileId}}},"modId":100,"fileName":"{{{fileName}}}","downloadUrl":"https://cdn.example/{{{fileName}}}","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler()
            .Json(FileBody(1, "plugin-1.0.0.jar")).Bytes("v1-bytes").Json("""{"data":{"name":"My Plugin"}}""")
            .Json(FileBody(2, "plugin-2.0.0.jar")).Bytes("v2-bytes").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);
        await service.InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        var oldPath = Path.Combine(started.WorkingDirectory, "plugins", "plugin-1.0.0.jar");
        await using (new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await service.InstallAsync(started.Supervisor, 100, 2, includeDependencies: false, CancellationToken.None);

            var warning = Assert.Single(result.Warnings);
            Assert.Contains("plugin-2.0.0.jar", warning);
            Assert.Contains("plugin-1.0.0.jar", warning);
        }

        Assert.True(File.Exists(Path.Combine(started.WorkingDirectory, "plugins", "plugin-2.0.0.jar")));
        var listed = Assert.Single(await service.ListInstalledAsync(started.Supervisor));
        Assert.Equal("plugin-2.0.0.jar", listed.FileName);
    }

    [Fact]
    public async Task Remove_deletes_the_file_and_forgets_the_install()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var handler = new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}""");
        var service = NewService(handler, started.ApiKey, started.Settings);
        await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);
        var jarPath = Path.Combine(started.WorkingDirectory, "plugins", "plugin.jar");
        Assert.True(File.Exists(jarPath));

        var removed = await service.RemoveAsync(started.Supervisor, 12345);

        Assert.True(removed);
        Assert.False(File.Exists(jarPath));
        Assert.Empty(await service.ListInstalledAsync(started.Supervisor));
    }

    [Fact]
    public async Task Remove_reports_a_clear_error_when_the_server_has_never_been_started()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var service = NewService(new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings);
        await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        // A tracked install can outlive the process that made it — this supervisor
        // shares the tracked install's ServerId but was never started, so its
        // ActiveProfile is null, the same shape ServerScope hands back for a
        // profile nobody has started this run.
        var neverStarted = new ServerSupervisor(
            started.Supervisor.ServerId, new EventBroker(), started.Settings, new HttpClient(),
            NullLogger<ServerSupervisor>.Instance,
            new RconSecretStore(
                started.Settings,
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(started.WorkingDirectory, "dpkeys"))),
                NullLogger<RconSecretStore>.Instance));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(neverStarted, 12345));

        Assert.Equal("No server has been started yet.", ex.Message);
        Assert.Single(await service.ListInstalledAsync(started.Supervisor));
    }

    [Fact]
    public async Task Remove_reports_a_clear_error_when_the_file_is_locked()
    {
        if (!OperatingSystem.IsWindows()) return; // POSIX unlink succeeds on an open file

        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var service = NewService(new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings);
        await service.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);
        var jarPath = Path.Combine(started.WorkingDirectory, "plugins", "plugin.jar");

        await using (new FileStream(jarPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(started.Supervisor, 12345));
            Assert.Contains("plugin.jar", ex.Message);
        }

        Assert.Single(await service.ListInstalledAsync(started.Supervisor));
    }

    [Fact]
    public async Task Installed_tracking_round_trips_through_disk_for_a_new_service_instance()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        const string fileBody = """
            {"data":{"id":999,"modId":12345,"fileName":"plugin.jar","downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[]}}
            """;
        var writer = NewService(new StubHandler().Json(fileBody).Bytes("hello").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings);
        await writer.InstallAsync(started.Supervisor, 12345, 999, includeDependencies: false, CancellationToken.None);

        // A fresh CurseForgeService, same AppDataPath, no HTTP calls made — this
        // only exercises curseforge-installs.json, not the write path above.
        var reader = NewService(new StubHandler(), started.ApiKey, started.Settings);

        var listed = Assert.Single(await reader.ListInstalledAsync(started.Supervisor));
        Assert.Equal(12345, listed.ModId);
    }

    // ── Loosely tagged plugin versions ───────────────────────────────────

    private const string NoFiles = """{"data":[]}""";

    private static async Task<(CurseForgeFileList Result, StubHandler Handler)> ListFilesAsync(
        ServerType type, string minecraftVersion, StubHandler handler)
    {
        var settings = new SettingsHolder(Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid()));
        var service = NewService(handler, await NewApiKeyStoreAsync(settings, "test-key"), settings);
        var profile = new ServerProfile { Name = "x", Type = type, MinecraftVersion = minecraftVersion };
        return (await service.GetFilesAsync(profile, 100, CancellationToken.None), handler);
    }

    [Fact]
    public async Task Search_does_not_filter_plugins_by_version_but_does_filter_mods()
    {
        var settings = new SettingsHolder(Path.Combine(Path.GetTempPath(), "cc-curseforge-settings-" + Guid.NewGuid()));
        var handler = new StubHandler().Json(NoFiles).Json(NoFiles);
        var service = NewService(handler, await NewApiKeyStoreAsync(settings, "test-key"), settings);

        foreach (var type in new[] { ServerType.Paper, ServerType.Fabric })
            await service.SearchAsync(new ServerProfile { Name = "x", Type = type, MinecraftVersion = "26.4.1" }, "q", 0, 20, CancellationToken.None);

        Assert.DoesNotContain("gameVersion", handler.RequestUris[0].Query);
        Assert.Equal("""["26.4.1","26.4"]""", QueryParam(handler.RequestUris[1], "gameVersions"));
    }

    [Fact]
    public async Task Files_use_the_exact_version_when_it_has_any()
    {
        var (result, handler) = await ListFilesAsync(ServerType.Paper, "26.4.1", new StubHandler().Json(FileListBody(1)));

        Assert.True(result.VersionMatched);
        Assert.Single(result.Files);
        Assert.Equal("26.4.1", QueryParam(Assert.Single(handler.RequestUris), "gameVersion"));
    }

    [Fact]
    public async Task Files_fall_back_to_the_version_without_its_patch_number()
    {
        var (result, handler) = await ListFilesAsync(ServerType.Paper, "26.4.1", new StubHandler().Json(NoFiles).Json(FileListBody(1)));

        Assert.True(result.VersionMatched);
        Assert.Single(result.Files);
        Assert.Equal("26.4", QueryParam(handler.RequestUris[1], "gameVersion"));
    }

    [Theory]
    [InlineData("26.4.1", 3)]
    [InlineData("26.4", 2)] // nothing shorter to try
    public async Task Files_list_every_version_marked_unmatched_when_none_is_tagged_for_the_server(string version, int requests)
    {
        var handler = new StubHandler();
        for (var i = 1; i < requests; i++) handler.Json(NoFiles);

        var (result, _) = await ListFilesAsync(ServerType.Paper, version, handler.Json(FileListBody(1)));

        Assert.False(result.VersionMatched);
        Assert.Single(result.Files);
        Assert.Equal(requests, handler.RequestUris.Count);
        Assert.DoesNotContain("gameVersion", handler.RequestUris[^1].Query);
    }

    [Fact]
    public async Task Files_for_a_mod_fall_back_to_the_shorter_version_for_the_same_loader_but_no_further()
    {
        var (found, handler) = await ListFilesAsync(ServerType.NeoForge, "26.4.1", new StubHandler().Json(NoFiles).Json(FileListBody(1)));

        Assert.False(found.VersionMatched); // so the user is told
        Assert.Single(found.Files);
        Assert.Equal("26.4", QueryParam(handler.RequestUris[1], "gameVersion"));
        Assert.Equal("6", QueryParam(handler.RequestUris[1], "modLoaderType"));

        var (none, _) = await ListFilesAsync(ServerType.NeoForge, "26.4.1", new StubHandler().Json(NoFiles).Json(NoFiles));
        Assert.Empty(none.Files);
    }

    // ── Dependencies ─────────────────────────────────────────────────────

    private static string FileJson(int modId, int[] requires, string? url = "auto", string channel = "1", int id = 0) => $$"""
        {"id":{{(id == 0 ? modId * 10 : id)}},"modId":{{modId}},"fileName":"mod{{modId}}.jar","fileLength":5,"gameVersions":[],"releaseType":{{channel}},
         "downloadUrl":{{(url is null ? "null" : $"\"https://cdn.example/{modId}.jar\"")}},
         "dependencies":[{{string.Join(",", requires.Select(r => $$"""{"modId":{{r}},"relationType":3}"""))}}]}
        """;
    private static string One(string file) => $$"""{"data":{{file}} }""";
    private static string Many(params string[] files) => $$"""{"data":[{{string.Join(",", files)}}]}""";
    private static string Named(string name) => $$"""{"data":{"name":"{{name}}"} }""";

    [Fact]
    public async Task Install_follows_dependencies_of_dependencies_and_survives_a_cycle()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        var ask = new StubHandler()
            .Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, [3, 1]))).Json(Many(FileJson(3, [2])))
            .Json(Named("Balm")).Json(Named("Fabric API"));

        var question = await NewService(ask, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: false, CancellationToken.None);

        Assert.Equal(["Balm", "Fabric API"], question.RequiredDependencies.Select(d => d.ModName));

        var install = new StubHandler()
            .Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, [3, 1]))).Json(Many(FileJson(3, [2])))
            .Bytes("a").Json(Named("Waystones")).Bytes("b").Json(Named("Balm")).Bytes("c").Json(Named("Fabric API"));
        var result = await NewService(install, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: true, CancellationToken.None);

        Assert.Equal([1, 2, 3], result.Installed.Select(i => i.ModId));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Install_does_not_ask_about_or_fetch_a_dependency_that_is_already_installed()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        await NewService(new StubHandler().Json(One(FileJson(2, []))).Bytes("b").Json(Named("Balm")), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 2, 20, includeDependencies: false, CancellationToken.None);

        var handler = new StubHandler().Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, []))).Bytes("a").Json(Named("Waystones"));
        var result = await NewService(handler, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: false, CancellationToken.None);

        Assert.False(result.NeedsDependencyConfirmation);
        Assert.Equal(1, Assert.Single(result.Installed).ModId);
    }

    [Fact]
    public async Task Install_does_not_ask_about_a_dependency_whose_file_was_put_there_another_way()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        Directory.CreateDirectory(Path.Combine(started.WorkingDirectory, "mods"));
        await File.WriteAllTextAsync(Path.Combine(started.WorkingDirectory, "mods", "mod2.jar"), "by hand");

        var handler = new StubHandler().Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, []))).Bytes("a").Json(Named("Main"));
        var result = await NewService(handler, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: false, CancellationToken.None);

        Assert.False(result.NeedsDependencyConfirmation);
        Assert.Equal("by hand", await File.ReadAllTextAsync(Path.Combine(started.WorkingDirectory, "mods", "mod2.jar")));
    }

    [Fact]
    public async Task Install_reports_a_blocked_dependency_as_a_warning_not_a_failure()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        var handler = new StubHandler()
            .Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, [], url: null)))
            .Bytes("a").Json(Named("Main")).Status(HttpStatusCode.Forbidden);

        var result = await NewService(handler, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: true, CancellationToken.None);

        Assert.Equal(1, Assert.Single(result.Installed).ModId);
        Assert.Contains("disabled third-party downloads", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task Install_prefers_a_release_over_a_newer_beta_for_a_dependency()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        var handler = new StubHandler()
            .Json(One(FileJson(1, [2]))).Json(Many(FileJson(2, [], channel: "2", id: 22), FileJson(2, [], id: 21)))
            .Bytes("a").Json(Named("Main")).Bytes("b").Json(Named("Dep"));

        var result = await NewService(handler, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 1, 10, includeDependencies: true, CancellationToken.None);

        Assert.Equal(21, result.Installed.Single(i => i.ModId == 2).FileId);
    }

    [Fact]
    public async Task Install_warns_about_a_required_dependency_with_no_matching_file()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper, "26.4.1");
        const string mainFileBody = """
            {"data":{"id":999,"modId":100,"fileName":"main.jar","downloadUrl":"https://cdn.example/main.jar","fileLength":5,"gameVersions":[],
             "dependencies":[{"modId":200,"relationType":3}]}}
            """;
        var handler = new StubHandler()
            .Json(mainFileBody).Json(NoFiles).Json(NoFiles)
            .Bytes("main-bytes").Json("""{"data":{"name":"Main Plugin"}}""").Json("""{"data":{"name":"Vault"}}""");

        var result = await NewService(handler, started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 999, includeDependencies: true, CancellationToken.None);

        Assert.Equal(100, Assert.Single(result.Installed).ModId);
        Assert.Contains("Vault", Assert.Single(result.Warnings));
    }

    // ── Check for updates ────────────────────────────────────────────────

    // GetFileAsync's single-file shape ({"data": {...}}), for install calls.
    private static string SimpleFileBody(int fileId, string displayName = "", int modId = 100) => $$$"""
        {"data":{"id":{{{fileId}}},"modId":{{{modId}}},"fileName":"plugin.jar","displayName":"{{{displayName}}}",
         "downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[],"releaseType":1}}
        """;

    // GetModFilesAsync's list shape ({"data": [...]})  — each array element is
    // a bare file object, unlike SimpleFileBody's single-file wrapper above.
    private static string FileListBody(int fileId, string displayName = "", int modId = 100) => $$$"""
        {"data":[{"id":{{{fileId}}},"modId":{{{modId}}},"fileName":"plugin.jar","displayName":"{{{displayName}}}",
         "downloadUrl":"https://cdn.example/plugin.jar","fileLength":5,"gameVersions":[],"releaseType":1}]}
        """;

    // See ModrinthServiceTests.ProfileFor's own comment — same reasoning.
    private static ServerProfile ProfileFor(StartedSupervisor started, string minecraftVersion = "1.21.4")
        => new() { Id = started.Supervisor.ServerId, Name = "x", Type = ServerType.Paper, MinecraftVersion = minecraftVersion };

    [Fact]
    public async Task CheckUpdates_flags_a_mod_whose_newest_compatible_file_differs_from_installed()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        const string filesBody = """
            {"data":[{"id":2,"modId":100,"fileName":"plugin2.jar","displayName":"Plugin v2","fileLength":5,"gameVersions":[],"releaseType":1}]}
            """;
        var checker = NewService(new StubHandler().Json(filesBody), started.ApiKey, started.Settings);

        var status = Assert.Single(await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None));

        Assert.Equal(100, status.ModId);
        Assert.Equal(1, status.InstalledFileId);
        Assert.Equal(2, status.LatestFileId);
        Assert.Equal("Plugin v2", status.LatestDisplayName);
        Assert.True(status.UpdateAvailable);
        Assert.Null(status.Unavailable);
    }

    [Fact]
    public async Task CheckUpdates_reports_up_to_date_when_the_newest_file_is_the_installed_one()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        var checker = NewService(new StubHandler().Json(FileListBody(1)), started.ApiKey, started.Settings);

        var status = Assert.Single(await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None));

        Assert.False(status.UpdateAvailable);
        Assert.Null(status.Unavailable);
    }

    [Fact]
    public async Task CheckUpdates_marks_a_mod_with_no_compatible_file_left_as_unavailable()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        // Exactly two responses: the exact version, then "1.21". A third request (all versions)
        // would throw — an update must never be offered from files for other versions.
        var checker = NewService(new StubHandler().Json("""{"data":[]}""").Json("""{"data":[]}"""), started.ApiKey, started.Settings);

        var status = Assert.Single(await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None));

        Assert.False(status.UpdateAvailable);
        Assert.NotNull(status.Unavailable);
    }

    [Fact]
    public async Task CheckUpdates_survives_one_mod_failing_and_still_checks_the_rest()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1, modId: 100)).Bytes("bytes1").Json("""{"data":{"name":"Plugin One"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);
        await NewService(new StubHandler().Json(SimpleFileBody(1, modId: 200)).Bytes("bytes2").Json("""{"data":{"name":"Plugin Two"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 200, 1, includeDependencies: false, CancellationToken.None);

        var checker = NewService(
            new StubHandler().Status(HttpStatusCode.NotFound).Json(FileListBody(2, "Plugin Two v2", 200)),
            started.ApiKey, started.Settings);

        var results = await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None);

        Assert.Equal(2, results.Count);
        var mod100 = results.Single(r => r.ModId == 100);
        Assert.NotNull(mod100.Unavailable);
        var mod200 = results.Single(r => r.ModId == 200);
        Assert.Null(mod200.Unavailable);
        Assert.True(mod200.UpdateAvailable);
    }

    [Fact]
    public async Task CheckUpdates_returns_nothing_for_a_profile_with_no_tracked_installs_without_making_a_request()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        var handler = new StubHandler(); // no responses queued — a call would throw
        var checker = NewService(handler, started.ApiKey, started.Settings);

        var results = await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None);

        Assert.Empty(results);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task CheckUpdates_filters_by_the_profiles_loader_and_minecraft_version()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Fabric);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Mod"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        var handler = new StubHandler().Json(FileListBody(1));
        var checker = NewService(handler, started.ApiKey, started.Settings);

        await checker.CheckUpdatesAsync(new ServerProfile { Id = started.Supervisor.ServerId, Name = "x", Type = ServerType.Fabric, MinecraftVersion = "1.21.4" }, CancellationToken.None);

        var uri = handler.RequestUris[0];
        Assert.Equal("4", QueryParam(uri, "modLoaderType"));
        Assert.Equal("1.21.4", QueryParam(uri, "gameVersion"));
    }

    [Fact]
    public async Task CheckUpdates_works_for_a_profile_this_process_never_started()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        var checker = NewService(new StubHandler().Json(FileListBody(2, "v2")), started.ApiKey, started.Settings);

        var status = Assert.Single(await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None));

        Assert.True(status.UpdateAvailable);
    }

    [Fact]
    public async Task CheckUpdates_throws_when_no_api_key_is_configured_and_something_is_tracked()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        await NewService(new StubHandler().Json(SimpleFileBody(1)).Bytes("bytes").Json("""{"data":{"name":"My Plugin"}}"""), started.ApiKey, started.Settings)
            .InstallAsync(started.Supervisor, 100, 1, includeDependencies: false, CancellationToken.None);

        // started.ApiKey already persisted "test-key" to disk during install —
        // a fresh store instance would still read that same file, so the key
        // must be explicitly removed to actually simulate "none configured".
        await started.ApiKey.RemoveAsync();
        var handler = new StubHandler(); // no responses queued — the key check must reject first
        var checker = NewService(handler, started.ApiKey, started.Settings);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None));

        Assert.Contains("API key", ex.Message);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task CheckUpdates_returns_nothing_without_demanding_an_api_key_when_nothing_is_tracked()
    {
        await using var started = await StartedSupervisor.CreateAsync(ServerType.Paper);
        var noKey = await NewApiKeyStoreAsync(started.Settings, apiKey: null);
        var handler = new StubHandler();
        var checker = NewService(handler, noKey, started.Settings);

        var results = await checker.CheckUpdatesAsync(ProfileFor(started), CancellationToken.None);

        Assert.Empty(results);
        Assert.Empty(handler.RequestUris);
    }
}
